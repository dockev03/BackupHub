using BackupHub.Agent.Browsing;
using BackupHub.Agent.Configuration;
using BackupHub.Agent.Databases;
using BackupHub.Agent.Docker;
using BackupHub.Agent.Jobs;
using BackupHub.Agent.Tests.Jobs;
using BackupHub.Agent.Tools;
using BackupHub.Contracts.V1;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BackupHub.Agent.Tests.Databases;

/// <summary>
/// Sub-step 06a-3 (F01): a database source becomes one snapshot per database, streamed by
/// <c>restic backup --stdin-from-command</c>, with a fake restic and fake clients. The agent's configuration is
/// checked before any secret is asked for; the password reaches the dump through the environment only.
/// </summary>
public sealed class DatabaseBackupTests : IDisposable
{
    private static readonly Guid JobId = Guid.Parse("0193c6a4-0000-7000-8000-000000000011");
    private static readonly Guid RunId = Guid.Parse("0193c6a4-0000-7000-8000-000000000022");
    private static readonly Guid InstanceId = Guid.Parse("0193c6a4-0000-7000-8000-0000000000db");
    private const string DatabasePassword = "db-Secret-Value-42";

    private readonly string _directory = Directory.CreateTempSubdirectory("bh-db-").FullName;

    public DatabaseBackupTests()
    {
        Directory.CreateDirectory(Root);
        FakeTool.Script(_directory, "rclone", "exit 0");
        FakeTool.Script(_directory, "mariadb", "printf '%s\\n' information_schema mysql shop crm 'bad name'");
        FakeDump("printf '%s\\n' \"-- dump of $1\"\n[ \"$MYSQL_PWD\" = '" + DatabasePassword + "' ] || exit 2\nexit 0");
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Root => Path.Combine(_directory, "root");

    private string DataDirectory => Path.Combine(_directory, "data");

    private string CallsFile => Path.Combine(_directory, "calls");

    private string EnvFile => Path.Combine(_directory, "env");

    private string DumpPath => Path.Combine(_directory, "mariadb-dump");

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private void FakeDump(string body) => FakeTool.Script(_directory, "mariadb-dump", body);

    /// <summary>
    /// A fake restic: records each call, keeps no repository (always initialized), and for a backup with
    /// <c>--stdin-from-command</c> runs the command after <c>--</c> as restic does, failing when it fails.
    /// </summary>
    private void FakeRestic() => FakeTool.Script(_directory, "restic", $$"""
        cmd=""
        stdin=0
        for a in "$@"; do
          case "$a" in snapshots|init|backup|forget) [ -z "$cmd" ] && cmd="$a";; --stdin-from-command) stdin=1;; esac
        done
        printf '%s\n' "=== $cmd" "$@" >> '{{CallsFile}}'
        case "$cmd" in
          snapshots|forget) exit 0;;
          backup)
            export -p >> '{{EnvFile}}'
            if [ "$stdin" = 1 ]; then
              while [ $# -gt 0 ] && [ "$1" != "--" ]; do shift; done
              shift
              "$@" > /dev/null || { echo "Fatal: command failed: exit status 2" >&2; exit 1; }
            fi
            echo '{{ResticOutputTests.SummaryLine}}'
            exit 0;;
        esac
        exit 1
        """);

    private (BackupExecutor Executor, AgentOptions Options) Executor(bool dockerEnabled = false, bool withTools = true)
    {
        var options = new AgentOptions
        {
            DataDirectory = DataDirectory,
            ResticPath = Path.Combine(_directory, "restic"),
            RclonePath = Path.Combine(_directory, "rclone"),
        };
        options.Docker.Enabled = dockerEnabled;
        if (withTools)
        {
            options.Databases.Tools["mariadb-dump"] = DumpPath;
            options.Databases.Tools["mariadb"] = Path.Combine(_directory, "mariadb");
        }

        var wrapped = Options.Create(options);
        var dumper = new DatabaseDumper(
            wrapped,
            new DockerCli(wrapped),
            new DiscoveredContainers(DataDirectory, NullLogger<DiscoveredContainers>.Instance),
            new DatabaseTools(wrapped),
            NullLogger<DatabaseDumper>.Instance);
        var guard = new PathGuard([Root], BrowsingExclusions.Default(DataDirectory));
        return (new BackupExecutor(wrapped, new ToolVersionDetector(wrapped, NullLogger<ToolVersionDetector>.Instance), guard, NullLogger<BackupExecutor>.Instance, dumper), options);
    }

    private static DatabaseSource LocalSource(params string[] databases)
    {
        var source = new DatabaseSource
        {
            InstanceId = InstanceId.ToString(),
            Engine = DbEngine.Mariadb,
            Mode = DbAccessMode.Local,
            Username = "backup",
            HasPassword = true,
        };
        source.Databases.Add(databases);
        return source;
    }

    private static BackupRequest Request(DatabaseSource source, IReadOnlyList<string>? paths = null) =>
        new(JobId, RunId, paths ?? [], [], 256) { DatabaseSources = [source] };

    private static GetJobSecretsResponse SecretsWithDatabasePassword()
    {
        var response = JobSecretsTests.Valid();
        response.DatabasePasswords[InstanceId.ToString()] = DatabasePassword;
        return response;
    }

    private async Task<List<string[]>> Calls()
    {
        var calls = new List<string[]>();
        if (!File.Exists(CallsFile))
        {
            return calls;
        }

        foreach (var line in await File.ReadAllLinesAsync(CallsFile, Ct))
        {
            if (line.StartsWith("=== ", StringComparison.Ordinal))
            {
                calls.Add([line[4..]]);
            }
            else
            {
                calls[^1] = [.. calls[^1], line];
            }
        }

        return calls;
    }

    [Fact]
    public async Task EveryDatabase_BecomesItsOwnStreamedSnapshot_WithThePasswordInTheEnvironmentOnly()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        FakeRestic();
        var secrets = new FakeSecrets(SecretsWithDatabasePassword());

        var outcome = await Executor().Executor.RunAsync(Request(LocalSource()), secrets, null, Ct);

        outcome.Succeeded.Should().BeTrue(outcome.ErrorMessage);
        outcome.ErrorMessage.Should().Contain("1 database(s) skipped");
        outcome.Summary.Should().Be(new ResticSummary(ResticOutputTests.SnapshotId, 10, 4, 6, 8192, 20, 2000, 3.0));
        var calls = await Calls();
        calls.Select(c => c[0]).Should().Equal("snapshots", "backup", "backup");
        calls[1][6..].Should().Equal(
            "backup", "--tag", $"bh-job:{JobId:D}", "--tag", $"bh-db:{InstanceId:D}/shop", "--stdin-filename", $"mariadb/{InstanceId:D}/shop.sql",
            "--limit-upload=256", "--stdin-from-command", "--", DumpPath,
            "--user=backup", "--single-transaction", "--routines", "--triggers", "--events", "--no-tablespaces", "shop");
        calls[2].Should().Contain($"bh-db:{InstanceId:D}/crm");
        calls.SelectMany(c => c).Should().NotContain(a => a.Contains(DatabasePassword, StringComparison.Ordinal));
        (await File.ReadAllTextAsync(EnvFile, Ct)).Should().Contain("MYSQL_PWD");
    }

    [Fact]
    public async Task PathsComeFirst_AndKeepTheirSnapshotId()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        FakeRestic();
        File.WriteAllText(Path.Combine(Root, "notes.txt"), "x");

        var outcome = await Executor().Executor.RunAsync(Request(LocalSource("shop"), [Path.Combine(Root, "notes.txt")]), new FakeSecrets(SecretsWithDatabasePassword()), null, Ct);

        outcome.Succeeded.Should().BeTrue(outcome.ErrorMessage);
        outcome.ErrorMessage.Should().BeNull();
        var calls = await Calls();
        calls.Select(c => c[0]).Should().Equal("snapshots", "backup", "backup");
        calls[1].Should().NotContain("--stdin-from-command");
        calls[2].Should().Contain("--stdin-from-command");
        outcome.Summary!.SnapshotId.Should().Be(ResticOutputTests.SnapshotId);
    }

    [Fact]
    public async Task AFailedDump_FailsTheRun_WithAMaskedMessage()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        FakeRestic();
        FakeDump($"echo \"mariadb-dump: Got error: 1045: Access denied (password {DatabasePassword})\" >&2\nexit 2");

        var outcome = await Executor().Executor.RunAsync(Request(LocalSource("shop")), new FakeSecrets(SecretsWithDatabasePassword()), null, Ct);

        outcome.Succeeded.Should().BeFalse();
        outcome.Failure.Should().Be(BackupFailure.Dump);
        outcome.ErrorMessage.Should().Contain("shop").And.NotContain(DatabasePassword).And.NotContain(JobSecretsTests.Password);
    }

    [Fact]
    public async Task AMissingStoredPassword_FailsTheRun()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        FakeRestic();

        var outcome = await Executor().Executor.RunAsync(Request(LocalSource("shop")), new FakeSecrets(JobSecretsTests.Valid()), null, Ct);

        outcome.Failure.Should().Be(BackupFailure.Dump);
        outcome.ErrorMessage.Should().Contain("did not send the password");
    }

    [Fact]
    public async Task AContainerInstance_WithoutTheDockerIntegration_IsRefused_BeforeAnySecret()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        FakeRestic();
        var secrets = new FakeSecrets(SecretsWithDatabasePassword());
        var source = LocalSource("shop");
        source.Mode = DbAccessMode.DockerContainer;
        source.ContainerId = new string('c', 64);

        var outcome = await Executor(dockerEnabled: true).Executor.RunAsync(Request(source), secrets, null, Ct);

        outcome.Failure.Should().Be(BackupFailure.DatabaseRefused);
        outcome.ErrorMessage.Should().Contain("docker.allowExec");
        secrets.Calls.Should().Be(0);
        (await Calls()).Should().BeEmpty();
    }

    [Fact]
    public async Task AContainerOutsideTheRegistry_IsRefused_BeforeAnySecret()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        FakeRestic();
        var secrets = new FakeSecrets(SecretsWithDatabasePassword());
        var source = LocalSource("shop");
        source.Mode = DbAccessMode.DockerContainer;
        source.ContainerId = new string('c', 64);
        var (executor, options) = Executor(dockerEnabled: true);
        options.Docker.AllowExec = true;

        var outcome = await executor.RunAsync(Request(source), secrets, null, Ct);

        outcome.Failure.Should().Be(BackupFailure.DatabaseRefused);
        outcome.ErrorMessage.Should().Contain("discovery");
        secrets.Calls.Should().Be(0);
    }

    [Fact]
    public async Task AMissingClient_IsRefused_BeforeAnySecret()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        FakeRestic();
        var secrets = new FakeSecrets(SecretsWithDatabasePassword());
        var (executor, options) = Executor(withTools: false);
        options.Databases.Tools["mariadb-dump"] = Path.Combine(_directory, "missing");

        var outcome = await executor.RunAsync(Request(LocalSource("shop")), secrets, null, Ct);

        outcome.Failure.Should().Be(BackupFailure.DatabaseRefused);
        outcome.ErrorMessage.Should().Contain("mariadb-dump");
        secrets.Calls.Should().Be(0);
    }

    [Fact]
    public async Task AMaliciousSource_IsRefused_BeforeAnySecret()
    {
        var secrets = new FakeSecrets(SecretsWithDatabasePassword());
        var source = LocalSource("--all-databases");

        var outcome = await Executor().Executor.RunAsync(Request(source), secrets, null, Ct);

        outcome.Failure.Should().Be(BackupFailure.DatabaseRefused);
        outcome.ErrorMessage.Should().NotContain("--all-databases");
        secrets.Calls.Should().Be(0);
    }

    private sealed class FakeSecrets(GetJobSecretsResponse response) : IJobSecretsClient
    {
        public int Calls { get; private set; }

        public Task<GetJobSecretsResponse> GetAsync(Guid jobId, Guid runId, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(response);
        }
    }
}
