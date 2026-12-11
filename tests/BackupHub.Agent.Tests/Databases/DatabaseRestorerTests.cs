using BackupHub.Agent.Configuration;
using BackupHub.Agent.Databases;
using BackupHub.Agent.Docker;
using BackupHub.Agent.Jobs;
using BackupHub.Agent.Tests.Jobs;
using BackupHub.Agent.Tools;
using BackupHub.Contracts.V1;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BackupHub.Agent.Tests.Databases;

/// <summary>
/// Sub-step 06b (F22): a restore streams <c>restic dump</c> into the engine's client, with a fake restic and a fake
/// client. The local configuration is checked before any secret; an existing database is never written without the
/// overwrite; an absent one is created first; the password only reaches the client through its environment.
/// </summary>
public sealed class DatabaseRestorerTests : IDisposable
{
    private static readonly Guid SourceId = Guid.Parse("0193c6a4-0000-7000-8000-0000000000db");
    private static readonly Guid OtherId = Guid.Parse("0193c6a4-0000-7000-8000-0000000000dc");
    private const string DatabasePassword = "db-Secret-Value-42";
    private const string DumpContent = "CREATE TABLE t (id int);\nINSERT INTO t VALUES (1);\n";

    private readonly string _directory = Directory.CreateTempSubdirectory("bh-restore-").FullName;

    public DatabaseRestorerTests()
    {
        FakeTool.Script(_directory, "rclone", "exit 0");
        // The content has no percent sign and does not start with -: printf reads it as its format, with its \n.
        FakeRestic($"printf '{DumpContent.Replace("\n", "\\n", StringComparison.Ordinal)}'\nexit 0");
        FakeClient("information_schema mysql shop");
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string CallsFile => Path.Combine(_directory, "calls");

    private string ReceivedFile => Path.Combine(_directory, "received");

    private string ClientEnvFile => Path.Combine(_directory, "client-env");

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    /// <summary>A fake restic: records its arguments, then runs <paramref name="dumpBody"/> for <c>dump</c>.</summary>
    private void FakeRestic(string dumpBody) => FakeTool.Script(_directory, "restic", $$"""
        printf '%s\n' "=== restic" "$@" >> '{{CallsFile}}'
        {{dumpBody}}
        """);

    /// <summary>
    /// A fake mariadb: lists <paramref name="databases"/> for <c>SHOW DATABASES</c>, records a <c>CREATE DATABASE</c>,
    /// and for <c>--binary-mode</c> copies its input to a file, checking the password in its environment.
    /// </summary>
    private void FakeClient(string databases, string restoreBody = "") => FakeTool.Script(_directory, "mariadb", $$"""
        printf '%s\n' "=== mariadb" "$@" >> '{{CallsFile}}'
        for a in "$@"; do
          case "$a" in
            --execute=SHOW*) printf '%s\n' {{databases}}; exit 0;;
            --execute=CREATE*) exit 0;;
            --binary-mode)
              export -p > '{{ClientEnvFile}}'
              [ "$MYSQL_PWD" = '{{DatabasePassword}}' ] || { echo "Access denied (password $MYSQL_PWD)" >&2; exit 2; }
              {{restoreBody}}
              /bin/cat > '{{ReceivedFile}}'
              exit 0;;
          esac
        done
        exit 1
        """);

    private DatabaseRestorer Restorer(bool withTools = true, bool dockerEnabled = false)
    {
        var options = new AgentOptions
        {
            DataDirectory = Path.Combine(_directory, "data"),
            ResticPath = Path.Combine(_directory, "restic"),
            RclonePath = Path.Combine(_directory, "rclone"),
        };
        options.Docker.Enabled = dockerEnabled;
        if (withTools)
        {
            options.Databases.Tools["mariadb"] = Path.Combine(_directory, "mariadb");
        }

        var wrapped = Options.Create(options);
        var dumper = new DatabaseDumper(
            wrapped,
            new DockerCli(wrapped),
            new DiscoveredContainers(options.DataDirectory, NullLogger<DiscoveredContainers>.Instance),
            new DatabaseTools(wrapped),
            NullLogger<DatabaseDumper>.Instance);
        return new DatabaseRestorer(wrapped, new ToolVersionDetector(wrapped, NullLogger<ToolVersionDetector>.Instance), dumper, NullLogger<DatabaseRestorer>.Instance);
    }

    private static DatabaseRestoreRequest Request(string target = "shop_restore_20261211", bool overwrite = false, Guid? targetId = null, Action<RestoreDatabase>? change = null)
    {
        var message = RestoreCommandsTests.Message(targetId: targetId, target: target, overwrite: overwrite);
        change?.Invoke(message);
        return DatabaseRestoreRequest.TryCreate(message, out var error) ?? throw new InvalidOperationException(error);
    }

    private static GetJobSecretsResponse Secrets(Guid? instanceId = null)
    {
        var response = JobSecretsTests.Valid();
        response.DatabasePasswords[(instanceId ?? SourceId).ToString()] = DatabasePassword;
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
    public async Task IntoANewDatabase_CreatesIt_ThenStreamsTheDump_WithThePasswordInTheEnvironmentOnly()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        var secrets = new FakeRestoreSecrets(Secrets());

        var outcome = await Restorer().RunAsync(Request(), secrets, Ct);

        outcome.Succeeded.Should().BeTrue(outcome.Message);
        outcome.Bytes.Should().Be(DumpContent.Length);
        (await File.ReadAllTextAsync(ReceivedFile, Ct)).Should().Be(DumpContent);
        var calls = await Calls();
        calls.Should().HaveCount(4);
        calls[0].Should().Contain("--execute=SHOW DATABASES");
        calls[1].Should().Contain("--execute=CREATE DATABASE `shop_restore_20261211`");
        // The client is started before restic: their two lines may come in either order.
        calls[2..].Should().ContainSingle(c => c[0] == "restic").Which
            .Should().Contain(["dump", "--tag", $"bh-db:{SourceId:D}/shop", "latest", $"/mariadb/{SourceId:D}/shop.sql"]);
        calls[2..].Should().ContainSingle(c => c[0] == "mariadb").Which.Should().Contain(["--binary-mode", "--database=shop_restore_20261211"]);
        calls.SelectMany(c => c).Should().NotContain(a => a.Contains(DatabasePassword, StringComparison.Ordinal));
        FakeTool.ExportedNames(await File.ReadAllTextAsync(ClientEnvFile, Ct)).Should().Contain("MYSQL_PWD").And.NotContain("RESTIC_PASSWORD");
        secrets.Calls.Should().Be(1);
    }

    [Fact]
    public async Task AnExistingDatabase_WithoutOverwrite_IsNeverWritten()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        FakeClient("information_schema shop shop_copy");

        var outcome = await Restorer().RunAsync(Request("shop_copy"), new FakeRestoreSecrets(Secrets()), Ct);

        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("already exists");
        (await Calls()).Select(c => c[0]).Should().Equal("mariadb");
        File.Exists(ReceivedFile).Should().BeFalse();
    }

    [Fact]
    public async Task Overwriting_AnExistingDatabase_DoesNotCreateIt()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");

        var outcome = await Restorer().RunAsync(Request("shop", overwrite: true), new FakeRestoreSecrets(Secrets()), Ct);

        outcome.Succeeded.Should().BeTrue(outcome.Message);
        var calls = await Calls();
        calls.Should().HaveCount(3);
        calls[0].Should().Contain("--execute=SHOW DATABASES");
        calls.Should().NotContain(c => c.Any(a => a.StartsWith("--execute=CREATE", StringComparison.Ordinal)));
        calls[1..].Select(c => c[0]).Should().BeEquivalentTo(["restic", "mariadb"]);
    }

    [Fact]
    public async Task AFailingSnapshot_KillsTheClient_AndSaysTheDatabaseMayBeIncomplete()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        FakeRestic($"echo 'Fatal: no matching snapshot found ({JobSecretsTests.Password})' >&2\nexit 1");

        var outcome = await Restorer().RunAsync(Request(), new FakeRestoreSecrets(Secrets()), Ct);

        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("restic could not read the snapshot").And.Contain("may be incomplete").And.NotContain(JobSecretsTests.Password);
    }

    [Fact]
    public async Task AFailingClient_FailsTheRestore_WithAMaskedMessage()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        FakeClient("information_schema shop", $"/bin/cat > /dev/null; echo \"ERROR 1064: syntax ({DatabasePassword})\" >&2; exit 1");

        var outcome = await Restorer().RunAsync(Request(), new FakeRestoreSecrets(Secrets()), Ct);

        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("mariadb failed").And.Contain("ERROR 1064").And.NotContain(DatabasePassword);
    }

    [Fact]
    public async Task APasswordForAnotherInstance_IsRefused()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        var secrets = Secrets();
        secrets.DatabasePasswords[OtherId.ToString()] = "other-secret";

        var outcome = await Restorer().RunAsync(Request(), new FakeRestoreSecrets(secrets), Ct);

        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("does not accept");
        (await Calls()).Should().BeEmpty();
    }

    [Fact]
    public async Task AMissingClient_IsRefused_BeforeAnySecret()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        var secrets = new FakeRestoreSecrets(Secrets());
        var restorer = Restorer(withTools: false);

        var outcome = await restorer.RunAsync(Request(), secrets, Ct);

        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("databases.tools");
        secrets.Calls.Should().Be(0);
    }

    [Fact]
    public async Task AContainerTarget_WithoutTheDockerIntegration_IsRefused_BeforeAnySecret()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        var secrets = new FakeRestoreSecrets(Secrets());
        var request = Request(change: m =>
        {
            m.Target.Mode = DbAccessMode.DockerContainer;
            m.Target.ContainerId = new string('c', 64);
        });

        var outcome = await Restorer(dockerEnabled: true).RunAsync(request, secrets, Ct);

        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("docker.allowExec");
        secrets.Calls.Should().Be(0);
    }

    [Fact]
    public async Task RefusedSecrets_FailTheRestore()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");

        var outcome = await Restorer().RunAsync(Request(), new FakeRestoreSecrets(null, new RpcException(new Status(StatusCode.PermissionDenied, "No."))), Ct);

        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("PermissionDenied");
        (await Calls()).Should().BeEmpty();
    }

    internal sealed class FakeRestoreSecrets(GetJobSecretsResponse? response, RpcException? error = null) : IRestoreSecretsClient
    {
        public int Calls { get; private set; }

        public Task<GetJobSecretsResponse> GetAsync(Guid restoreId, CancellationToken cancellationToken)
        {
            Calls++;
            return error is null ? Task.FromResult(response!) : Task.FromException<GetJobSecretsResponse>(error);
        }
    }
}
