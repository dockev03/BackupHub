using BackupHub.Agent.Configuration;
using BackupHub.Agent.Databases;
using BackupHub.Agent.Docker;
using BackupHub.Agent.Jobs;
using BackupHub.Agent.Processes;
using BackupHub.Agent.Tests.Jobs;
using BackupHub.Agent.Tools;
using BackupHub.Contracts.V1;
using DotNet.Testcontainers.Containers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Testcontainers.MariaDb;
using Testcontainers.MySql;
using Testcontainers.PostgreSql;

namespace BackupHub.Agent.Tests.Databases;

/// <summary>
/// Sub-step 06b (F22), real engines: a database of a MariaDB, MySQL or PostgreSQL container (Testcontainers) is backed up
/// by the agent's own commands with a real restic, then restored by <see cref="DatabaseRestorer"/> through
/// <c>docker exec --interactive</c>: into a new database first, then over the source with the overwrite. The restic given
/// to the restorer is a wrapper that swaps the rclone repository for the local one. Linux only; skipped without the
/// docker command line or restic (<c>BACKUPHUB_TEST_RESTIC</c>, or <c>/usr/local/bin/restic</c>).
/// </summary>
[Trait("Category", "RequiresDocker")]
public sealed class RealEngineRestoreTests : IDisposable
{
    private const string Marker = "bh-marker-06b";
    private const string Changed = "changed-after-backup";
    private const string DatabasePassword = "test-db-password";
    private const string NewName = "shop_restore_20261211";
    private static readonly Guid JobId = Guid.Parse("0193c6a4-0000-7000-8000-000000000011");
    private static readonly Guid InstanceId = Guid.Parse("0193c6a4-0000-7000-8000-0000000000db");
    private static readonly Guid OtherInstanceId = Guid.Parse("0193c6a4-0000-7000-8000-0000000000dc");

    private readonly string _directory = Directory.CreateTempSubdirectory("bh-real-restore-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Repository => Path.Combine(_directory, "repository");

    private static string? ResticPath =>
        new[] { Environment.GetEnvironmentVariable("BACKUPHUB_TEST_RESTIC"), "/usr/local/bin/restic", "/usr/bin/restic" }
            .FirstOrDefault(p => !string.IsNullOrEmpty(p) && File.Exists(p));

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static void SkipUnlessPossible()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Linux containers and a Linux restic.");
        Assert.SkipWhen(ResticPath is null, "restic is not installed (BACKUPHUB_TEST_RESTIC).");
        Assert.SkipWhen(DockerCli.DefaultPaths.All(p => !File.Exists(p)), "The docker command line is not installed.");
    }

    private (DatabaseDumper Dumper, IOptions<AgentOptions> Options) Agent(IContainer container, DbEngine engine)
    {
        var options = new AgentOptions
        {
            DataDirectory = Path.Combine(_directory, "data"),
            // The wrapper stands for restic and, being a file, for rclone: the local repository needs no rclone.
            ResticPath = FakeTool.Script(_directory, "restic-local", $"shift 4\nexec '{ResticPath}' -r '{Repository}' \"$@\""),
            RclonePath = Path.Combine(_directory, "restic-local"),
        };
        options.Docker.Enabled = true;
        options.Docker.AllowExec = true;
        var wrapped = Options.Create(options);
        var registry = new DiscoveredContainers();
        registry.Replace([new DiscoveredContainer(container.Id, "db", engine, string.Empty, 0, true)]);
        return (new DatabaseDumper(wrapped, new DockerCli(wrapped), registry, new DatabaseTools(wrapped), NullLogger<DatabaseDumper>.Instance), wrapped);
    }

    private static DatabaseSource Source(IContainer container, DbEngine engine, string username, Guid? instanceId = null) => new()
    {
        InstanceId = (instanceId ?? InstanceId).ToString(),
        Engine = engine,
        Mode = DbAccessMode.DockerContainer,
        ContainerId = container.Id,
        CredentialsFromContainer = true,
        Username = username,
    };

    /// <summary>Backs up the database <c>shop</c> as the agent does, into a local repository.</summary>
    private async Task BackUpAsync(DatabaseDumper dumper, DatabaseSource source)
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["RESTIC_PASSWORD"] = JobSecretsTests.Password,
            ["RESTIC_CACHE_DIR"] = Path.Combine(_directory, "cache"),
        };
        (await ChildProcessRunner.RunAsync(new ChildProcessStart(ResticPath!, ["-r", Repository, "init"], environment, TimeSpan.FromMinutes(1)), Ct)).ExitCode.Should().Be(0);
        var withDatabase = source.Clone();
        withDatabase.Databases.Add("shop");
        var target = DatabaseTarget.TryCreate(withDatabase, out var error);
        target.Should().NotBeNull(error);
        var planning = await dumper.PlanAsync(target!, null, Ct);
        planning.Error.Should().BeNull();
        var request = new BackupRequest(JobId, Guid.NewGuid(), [], []);
        foreach (var plan in planning.Plans)
        {
            var backupEnvironment = new Dictionary<string, string>(environment, StringComparer.Ordinal);
            foreach (var (name, value) in plan.Command.Environment)
            {
                backupEnvironment[name] = value;
            }

            var backup = await ChildProcessRunner.RunAsync(
                new ChildProcessStart(ResticPath!, ["-r", Repository, .. BackupExecutor.DumpBackupArguments(request, plan, plan.Command)], backupEnvironment, TimeSpan.FromMinutes(5)), Ct);
            backup.ExitCode.Should().Be(0, backup.StandardError);
        }
    }

    private static async Task<DatabaseRestoreOutcome> RestoreAsync(DatabaseDumper dumper, IOptions<AgentOptions> options, DatabaseSource target, string targetDatabase, bool overwrite)
    {
        var message = new RestoreDatabase
        {
            RestoreId = Guid.NewGuid().ToString(),
            JobId = JobId.ToString(),
            SourceInstanceId = InstanceId.ToString(),
            Database = "shop",
            Snapshot = RestoreCommands.Latest,
            Target = target,
            TargetDatabase = targetDatabase,
            Overwrite = overwrite,
        };
        var request = DatabaseRestoreRequest.TryCreate(message, out var error);
        request.Should().NotBeNull(error);
        var restorer = new DatabaseRestorer(options, new ToolVersionDetector(options, NullLogger<ToolVersionDetector>.Instance), dumper, NullLogger<DatabaseRestorer>.Instance);
        restorer.CheckLocally(request!).Should().BeNull();
        return await restorer.RunAsync(request!, new DatabaseRestorerTests.FakeRestoreSecrets(JobSecretsTests.Valid()), Ct);
    }

    private static async Task<string> QueryAsync(IContainer container, IList<string> command)
    {
        var result = await container.ExecAsync(command, Ct);
        result.ExitCode.Should().Be(0, result.Stderr);
        return result.Stdout.Trim();
    }

    /// <summary>Back up, restore to a new name, refuse it again without overwrite, then restore over the changed source.</summary>
    private async Task RoundTripAsync(IContainer container, DbEngine engine, string username, Func<string, IList<string>> select, IList<string> change)
    {
        var (dumper, options) = Agent(container, engine);
        var source = Source(container, engine, username);
        await BackUpAsync(dumper, source);

        var restored = await RestoreAsync(dumper, options, source, NewName, overwrite: false);
        restored.Succeeded.Should().BeTrue(restored.Message);
        restored.Bytes.Should().BePositive();
        (await QueryAsync(container, select(NewName))).Should().Be(Marker);

        var again = await RestoreAsync(dumper, options, source, NewName, overwrite: false);
        again.Succeeded.Should().BeFalse();
        again.Message.Should().Contain("already exists");

        await QueryAsync(container, change);
        (await QueryAsync(container, select("shop"))).Should().Be(Changed);
        var overwritten = await RestoreAsync(dumper, options, source, "shop", overwrite: true);
        overwritten.Succeeded.Should().BeTrue(overwritten.Message);
        (await QueryAsync(container, select("shop"))).Should().Be(Marker);
    }

    private static IList<string> MySqlCommand(string client, string sql) =>
        [client, "--user=root", $"--password={DatabasePassword}", "--skip-column-names", "--batch", $"--execute={sql}"];

    private const string Seed = $"CREATE TABLE notes (id INT PRIMARY KEY, body VARCHAR(64)); INSERT INTO notes VALUES (1, '{Marker}');";

    [Fact]
    public async Task MariaDb_IsRestoredIntoANewDatabase_ThenOverTheSource()
    {
        SkipUnlessPossible();
        await using var container = new MariaDbBuilder("mariadb:11.4").WithUsername("root").WithPassword(DatabasePassword).WithDatabase("shop").Build();
        await container.StartAsync(Ct);
        (await container.ExecScriptAsync(Seed, Ct)).ExitCode.Should().Be(0);

        await RoundTripAsync(
            container,
            DbEngine.Mariadb,
            "root",
            db => MySqlCommand("mariadb", $"SELECT body FROM `{db}`.notes"),
            MySqlCommand("mariadb", $"UPDATE shop.notes SET body = '{Changed}'"));
    }

    [Fact]
    public async Task MySql_IsRestoredIntoANewDatabase_ThenOverTheSource()
    {
        SkipUnlessPossible();
        await using var container = new MySqlBuilder("mysql:8.4").WithUsername("root").WithPassword(DatabasePassword).WithDatabase("shop").Build();
        await container.StartAsync(Ct);
        (await container.ExecScriptAsync(Seed, Ct)).ExitCode.Should().Be(0);

        await RoundTripAsync(
            container,
            DbEngine.Mysql,
            "root",
            db => MySqlCommand("mysql", $"SELECT body FROM `{db}`.notes"),
            MySqlCommand("mysql", $"UPDATE shop.notes SET body = '{Changed}'"));
    }

    private static IList<string> Psql(string database, string sql) =>
        ["psql", "--username=postgres", $"--dbname={database}", "--no-align", "--tuples-only", $"--command={sql}"];

    [Fact]
    public async Task PostgreSql_IsRestoredIntoANewDatabase_ThenOverTheSource_AndOnAnotherInstanceWithoutOwners()
    {
        SkipUnlessPossible();
        await using var container = new PostgreSqlBuilder("postgres:17-alpine").WithUsername("postgres").WithPassword(DatabasePassword).WithDatabase("shop").Build();
        await container.StartAsync(Ct);
        (await container.ExecScriptAsync($"CREATE ROLE reporting; CREATE TABLE notes (id INT PRIMARY KEY, body TEXT); INSERT INTO notes VALUES (1, '{Marker}'); ALTER TABLE notes OWNER TO reporting;", Ct)).ExitCode.Should().Be(0);

        await RoundTripAsync(
            container,
            DbEngine.Postgresql,
            "postgres",
            db => Psql(db, "SELECT body FROM notes"),
            Psql("shop", $"UPDATE notes SET body = '{Changed}'"));
        (await QueryAsync(container, Psql("shop", "SELECT tableowner FROM pg_tables WHERE tablename = 'notes'"))).Should().Be("reporting", "the same instance keeps the owners");

        // Another instance of the agent (here the same server under another id): owners and privileges are left out.
        var (dumper, options) = Agent(container, DbEngine.Postgresql);
        var other = await RestoreAsync(dumper, options, Source(container, DbEngine.Postgresql, "postgres", OtherInstanceId), "shop_copy", overwrite: false);
        other.Succeeded.Should().BeTrue(other.Message);
        (await QueryAsync(container, Psql("shop_copy", "SELECT tableowner FROM pg_tables WHERE tablename = 'notes'"))).Should().Be("postgres");
    }
}
