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
/// Sub-step 06d (F03), with a fake restic and fake clients. MongoDB: the agent pipes <c>mongodump</c> into
/// <c>restic backup --stdin</c>, the password on the dump's input only, and kills restic when the dump fails (no
/// snapshot). SQLite: <c>sqlite3 .backup</c> into a copy file of the agent (<c>0600</c>), fed to restic, then deleted
/// whatever happens; the file itself is checked like a path source, before any secret.
/// </summary>
public sealed class MoreEnginesBackupTests : IDisposable
{
    private static readonly Guid JobId = Guid.Parse("0193c6a4-0000-7000-8000-000000000011");
    private static readonly Guid RunId = Guid.Parse("0193c6a4-0000-7000-8000-000000000022");
    private static readonly Guid InstanceId = Guid.Parse("0193c6a4-0000-7000-8000-0000000000db");
    private const string DatabasePassword = "db-Secret-Value-42";

    private readonly string _directory = Directory.CreateTempSubdirectory("bh-f03-").FullName;

    public MoreEnginesBackupTests()
    {
        Directory.CreateDirectory(Root);
        FakeTool.Script(_directory, "rclone", "exit 0");
        FakeRestic();
        FakeMongoDump($"read -r pw\n[ \"$pw\" = '{DatabasePassword}' ] || {{ echo 'auth failed' >&2; exit 3; }}\nprintf 'ARCHIVE %s' \"$*\"");
        FakeSqlite("/bin/cat \"$3\" > \"$copy\"");
        File.WriteAllText(DatabaseFile, "SQLite format 3 shop");
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Root => Path.Combine(_directory, "root");

    private string DatabaseFile => Path.Combine(Root, "app.db");

    private string DataDirectory => Path.Combine(_directory, "data");

    private string CopyDirectory => Path.Combine(DataDirectory, "dumps");

    private string CallsFile => Path.Combine(_directory, "calls");

    private string ReceivedFile => Path.Combine(_directory, "received");

    private string SnapshotsFile => Path.Combine(_directory, "snapshots");

    private string CopyModeFile => Path.Combine(_directory, "copy-mode");

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private void FakeMongoDump(string body) => FakeTool.Script(_directory, "mongodump", body);

    /// <summary>A fake sqlite3: <c>-batch -bail &lt;file&gt; ".backup '&lt;copy&gt;'"</c>; the body sees <c>$copy</c>.</summary>
    private void FakeSqlite(string body) => FakeTool.Script(_directory, "sqlite3", $$"""
        copy=$(printf '%s' "$4" | /usr/bin/sed -e "s/^.backup '//" -e "s/'$//")
        /usr/bin/stat -c '%a' "$copy" > '{{CopyModeFile}}'
        {{body}}
        """);

    /// <summary>
    /// A fake restic: records each call; a backup with <c>--stdin</c> keeps its input, and only once the input is
    /// complete (killed before, it leaves no snapshot) records a snapshot and prints a summary.
    /// </summary>
    private void FakeRestic(string onBackup = "") => FakeTool.Script(_directory, "restic", $$"""
        cmd=""
        for a in "$@"; do
          case "$a" in snapshots|init|backup|forget) [ -z "$cmd" ] && cmd="$a";; esac
        done
        printf '%s\n' "=== $cmd" "$@" >> '{{CallsFile}}'
        case "$cmd" in
          snapshots|forget) exit 0;;
          backup)
            {{onBackup}}
            /bin/cat > '{{ReceivedFile}}' || exit 1
            echo snapshot >> '{{SnapshotsFile}}'
            echo '{{ResticOutputTests.SummaryLine}}'
            exit 0;;
        esac
        exit 1
        """);

    private (BackupExecutor Executor, DatabaseDumper Dumper) Executor()
    {
        var options = new AgentOptions
        {
            DataDirectory = DataDirectory,
            ResticPath = Path.Combine(_directory, "restic"),
            RclonePath = Path.Combine(_directory, "rclone"),
        };
        options.Databases.Tools["mongodump"] = Path.Combine(_directory, "mongodump");
        options.Databases.Tools["sqlite3"] = Path.Combine(_directory, "sqlite3");
        var wrapped = Options.Create(options);
        var dumper = new DatabaseDumper(
            wrapped,
            new DockerCli(wrapped),
            new DiscoveredContainers(DataDirectory, NullLogger<DiscoveredContainers>.Instance),
            new DatabaseTools(wrapped),
            NullLogger<DatabaseDumper>.Instance);
        var guard = new PathGuard([Root], BrowsingExclusions.Default(DataDirectory));
        return (new BackupExecutor(wrapped, new ToolVersionDetector(wrapped, NullLogger<ToolVersionDetector>.Instance), guard, NullLogger<BackupExecutor>.Instance, dumper), dumper);
    }

    private static DatabaseSource Mongo() => new()
    {
        InstanceId = InstanceId.ToString(),
        Engine = DbEngine.Mongodb,
        Mode = DbAccessMode.Local,
        Username = "backup",
        HasPassword = true,
        Databases = { "shop" },
    };

    private DatabaseSource Sqlite(string? path = null) => new()
    {
        InstanceId = InstanceId.ToString(),
        Engine = DbEngine.Sqlite,
        Mode = DbAccessMode.Local,
        FilePath = path ?? DatabaseFile,
    };

    private static BackupRequest Request(DatabaseSource source) => new(JobId, RunId, [], [], 0) { DatabaseSources = [source] };

    private static GetJobSecretsResponse Secrets(bool withPassword = true)
    {
        var response = JobSecretsTests.Valid();
        if (withPassword)
        {
            response.DatabasePasswords[InstanceId.ToString()] = DatabasePassword;
        }

        return response;
    }

    private string[] BackupCall()
    {
        var lines = File.ReadAllLines(CallsFile);
        var start = Array.IndexOf(lines, "=== backup");
        return [.. lines.Skip(start + 1).TakeWhile(l => !l.StartsWith("=== ", StringComparison.Ordinal))];
    }

    private string[] Copies() => Directory.Exists(CopyDirectory) ? Directory.GetFiles(CopyDirectory) : [];

    [Fact]
    public async Task MongoDb_IsPipedIntoResticStdin_WithThePasswordOnTheDumpsInputOnly()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");

        var outcome = await Executor().Executor.RunAsync(Request(Mongo()), new FakeSecrets(Secrets()), null, Ct);

        outcome.Succeeded.Should().BeTrue(outcome.ErrorMessage);
        BackupCall()[5..].Should().Equal(
            "backup", "--tag", $"bh-job:{JobId:D}", "--tag", $"bh-db:{InstanceId:D}/shop", "--stdin-filename", $"mongodb/{InstanceId:D}/shop.archive", "--stdin");
        (await File.ReadAllTextAsync(ReceivedFile, Ct)).Should().Be("ARCHIVE --username=backup --authenticationDatabase=admin --quiet --archive --db=shop");
        (await File.ReadAllTextAsync(CallsFile, Ct)).Should().NotContain(DatabasePassword);
    }

    [Fact]
    public async Task MongoDb_AFailedDump_KillsRestic_SoNoSnapshotIsMade()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        FakeMongoDump($"printf 'PARTIAL'\necho \"Failed: auth error for {DatabasePassword}\" >&2\nexit 12");

        var outcome = await Executor().Executor.RunAsync(Request(Mongo()), new FakeSecrets(Secrets()), null, Ct);

        outcome.Succeeded.Should().BeFalse();
        outcome.Failure.Should().Be(BackupFailure.Dump, "a dump's exit code 12 is not restic's wrong password");
        outcome.ErrorMessage.Should().Contain("The dump of shop").And.Contain("auth error").And.NotContain(DatabasePassword);
        File.Exists(SnapshotsFile).Should().BeFalse();
    }

    [Fact]
    public async Task Sqlite_IsCopiedIntoAPrivateFile_FedToRestic_ThenDeleted()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");

        var outcome = await Executor().Executor.RunAsync(Request(Sqlite()), new FakeSecrets(Secrets(withPassword: false)), null, Ct);

        outcome.Succeeded.Should().BeTrue(outcome.ErrorMessage);
        BackupCall()[5..].Should().Equal(
            "backup", "--tag", $"bh-job:{JobId:D}", "--tag", $"bh-db:{InstanceId:D}/main", "--stdin-filename", $"sqlite/{InstanceId:D}/main.sqlite", "--stdin");
        (await File.ReadAllTextAsync(ReceivedFile, Ct)).Should().Be("SQLite format 3 shop");
        (await File.ReadAllTextAsync(CopyModeFile, Ct)).Trim().Should().Be("600");
        Copies().Should().BeEmpty();
    }

    [Fact]
    public async Task Sqlite_AFailedCopy_FailsTheRun_AndDeletesTheCopy()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        FakeSqlite("echo 'Error: database is locked' >&2\nexit 1");

        var outcome = await Executor().Executor.RunAsync(Request(Sqlite()), new FakeSecrets(Secrets(withPassword: false)), null, Ct);

        outcome.Failure.Should().Be(BackupFailure.Dump);
        outcome.ErrorMessage.Should().Contain("database is locked");
        File.Exists(SnapshotsFile).Should().BeFalse();
        Copies().Should().BeEmpty();
    }

    [Fact]
    public async Task Sqlite_ACancelledRun_DeletesTheCopy()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        FakeRestic(onBackup: "/bin/sleep 30");
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var (executor, _) = Executor();

        var run = executor.RunAsync(Request(Sqlite()), new FakeSecrets(Secrets(withPassword: false)), null, cancel.Token);
        await WaitForAsync(() => Copies().Length > 0 && File.Exists(CallsFile) && File.ReadAllText(CallsFile).Contains("=== backup", StringComparison.Ordinal));
        await cancel.CancelAsync();
        var cancelled = async () => await run;

        await cancelled.Should().ThrowAsync<OperationCanceledException>();
        Copies().Should().BeEmpty();
    }

    [Fact]
    public void ACopyLeftByAKilledRun_IsPurged()
    {
        var (_, dumper) = Executor();
        Directory.CreateDirectory(CopyDirectory);
        File.WriteAllText(Path.Combine(CopyDirectory, "sqlite-0123.db"), "left");

        dumper.PurgeCopies().Should().Be(1);
        Copies().Should().BeEmpty();
    }

    [Theory]
    [InlineData("outside")]
    [InlineData("data")]
    [InlineData("missing")]
    [InlineData("directory")]
    public async Task Sqlite_AFileOutsideTheRoots_OrNotAFile_IsRefused_BeforeAnySecret(string kind)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        var outside = Path.Combine(_directory, "outside.db");
        File.WriteAllText(outside, "x");
        Directory.CreateDirectory(DataDirectory);
        var path = kind switch
        {
            "outside" => outside,
            "data" => Path.Combine(DataDirectory, "secrets.key"),
            "missing" => Path.Combine(Root, "missing.db"),
            _ => Root,
        };
        var secrets = new FakeSecrets(Secrets(withPassword: false));

        var outcome = await Executor().Executor.RunAsync(Request(Sqlite(path)), secrets, null, Ct);

        outcome.Failure.Should().Be(BackupFailure.DatabaseRefused);
        outcome.ErrorMessage.Should().Contain("SQLite file");
        secrets.Calls.Should().Be(0);
        File.Exists(CallsFile).Should().BeFalse();
    }

    [Fact]
    public async Task Sqlite_ALinkLeavingTheRoots_IsRefused()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Links need privileges under Windows.");
        var outside = Path.Combine(_directory, "outside.db");
        File.WriteAllText(outside, "x");
        var link = Path.Combine(Root, "link.db");
        File.CreateSymbolicLink(link, outside);
        var secrets = new FakeSecrets(Secrets(withPassword: false));

        var outcome = await Executor().Executor.RunAsync(Request(Sqlite(link)), secrets, null, Ct);

        outcome.Failure.Should().Be(BackupFailure.DatabaseRefused);
        secrets.Calls.Should().Be(0);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
        {
            await Task.Delay(50, Ct);
        }

        condition().Should().BeTrue();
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
