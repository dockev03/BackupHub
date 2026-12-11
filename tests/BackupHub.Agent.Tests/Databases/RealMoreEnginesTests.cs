using BackupHub.Agent.Browsing;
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
using Testcontainers.MongoDb;
using Testcontainers.Redis;

namespace BackupHub.Agent.Tests.Databases;

/// <summary>
/// Sub-step 06d (F03), real engines and a real restic: a MongoDB 8.0 and a Redis 7.4 container (Testcontainers) and a
/// SQLite file of the host are backed up by the agent's whole run (<see cref="BackupExecutor"/>), then restored: MongoDB
/// by <see cref="DatabaseRestorer"/> into a new database then over the source; Redis and SQLite as their manual
/// procedure says (docs/DATABASES.md), the snapshot loaded into a new Redis and read as a new SQLite file. The restic
/// given to the agent is a wrapper that swaps the rclone repository for a local one. Linux only; skipped without restic
/// (<c>BACKUPHUB_TEST_RESTIC</c>, or <c>/usr/local/bin/restic</c>), the docker command line, or <c>sqlite3</c>.
/// </summary>
[Trait("Category", "RequiresDocker")]
public sealed class RealMoreEnginesTests : IDisposable
{
    private const string Marker = "bh-marker-06d";
    private const string Changed = "changed-after-backup";
    private const string Sqlite3 = "/usr/bin/sqlite3";
    private static readonly Guid JobId = Guid.Parse("0193c6a4-0000-7000-8000-000000000011");
    private static readonly Guid InstanceId = Guid.Parse("0193c6a4-0000-7000-8000-0000000000db");

    private readonly string _directory = Directory.CreateTempSubdirectory("bh-real-f03-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Repository => Path.Combine(_directory, "repository");

    private string Root => Path.Combine(_directory, "root");

    private static string? ResticPath =>
        new[] { Environment.GetEnvironmentVariable("BACKUPHUB_TEST_RESTIC"), "/usr/local/bin/restic", "/usr/bin/restic" }
            .FirstOrDefault(p => !string.IsNullOrEmpty(p) && File.Exists(p));

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static void SkipUnlessPossible(bool docker = true)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Linux containers and a Linux restic.");
        Assert.SkipWhen(ResticPath is null, "restic is not installed (BACKUPHUB_TEST_RESTIC).");
        Assert.SkipWhen(docker && DockerCli.DefaultPaths.All(p => !File.Exists(p)), "The docker command line is not installed.");
        Assert.SkipWhen(!docker && !File.Exists(Sqlite3), "sqlite3 is not installed.");
    }

    private (BackupExecutor Executor, DatabaseDumper Dumper, IOptions<AgentOptions> Options) Agent(IContainer? container, DbEngine engine)
    {
        Directory.CreateDirectory(Root);
        var options = new AgentOptions
        {
            DataDirectory = Path.Combine(_directory, "data"),
            // The wrapper stands for restic and, being a file, for rclone: the local repository needs no rclone.
            ResticPath = FakeTool.Script(_directory, "restic-local", $"shift 4\nexec '{ResticPath}' -r '{Repository}' \"$@\""),
            RclonePath = Path.Combine(_directory, "restic-local"),
        };
        options.Docker.Enabled = true;
        options.Docker.AllowExec = true;
        options.Databases.Tools["sqlite3"] = Sqlite3;
        var wrapped = Options.Create(options);
        var registry = new DiscoveredContainers();
        if (container is not null)
        {
            registry.Replace([new DiscoveredContainer(container.Id, "db", engine, string.Empty, 0, true)]);
        }

        var dumper = new DatabaseDumper(wrapped, new DockerCli(wrapped), registry, new DatabaseTools(wrapped), NullLogger<DatabaseDumper>.Instance);
        var tools = new ToolVersionDetector(wrapped, NullLogger<ToolVersionDetector>.Instance);
        var guard = new PathGuard([Root], BrowsingExclusions.Default(options.DataDirectory));
        return (new BackupExecutor(wrapped, tools, guard, NullLogger<BackupExecutor>.Instance, dumper), dumper, wrapped);
    }

    private static DatabaseSource ContainerSource(IContainer container, DbEngine engine, bool credentialsFromContainer, params string[] databases)
    {
        var source = new DatabaseSource
        {
            InstanceId = InstanceId.ToString(),
            Engine = engine,
            Mode = DbAccessMode.DockerContainer,
            ContainerId = container.Id,
            CredentialsFromContainer = credentialsFromContainer,
        };
        source.Databases.Add(databases);
        return source;
    }

    /// <summary>Runs the agent's backup of <paramref name="source"/> into the local repository (initialized by the run).</summary>
    private static async Task BackUpAsync(BackupExecutor executor, DatabaseSource source)
    {
        var outcome = await executor.RunAsync(new BackupRequest(JobId, Guid.NewGuid(), [], []) { DatabaseSources = [source] }, new FakeSecrets(), null, Ct);
        outcome.Succeeded.Should().BeTrue(outcome.ErrorMessage);
        outcome.ErrorMessage.Should().BeNull();
    }

    /// <summary>The manual restore's first step: <c>restic dump</c> of the snapshot's file into <paramref name="file"/>.</summary>
    private async Task DumpToFileAsync(string tag, string snapshotFile, string file)
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["RESTIC_PASSWORD"] = JobSecretsTests.Password,
            ["RESTIC_CACHE_DIR"] = Path.Combine(_directory, "cache"),
        };
        var dump = await ChildProcessRunner.RunAsync(
            new ChildProcessStart(ResticPath!, ["-r", Repository, "dump", "--tag", tag, "--target", file, "latest", "/" + snapshotFile], environment, TimeSpan.FromMinutes(2)), Ct);
        dump.ExitCode.Should().Be(0, dump.StandardError);
    }

    private static async Task<string> QueryAsync(IContainer container, IList<string> command)
    {
        var result = await container.ExecAsync(command, Ct);
        result.ExitCode.Should().Be(0, result.Stderr);
        return result.Stdout.Trim();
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

    private static IList<string> Mongosh(string script) =>
        ["mongosh", "--quiet", "--norc", "--username=root", "--password=root-pw", "--authenticationDatabase=admin", "--eval", script];

    private static IList<string> MongoBody(string database) => Mongosh($"db.getSiblingDB('{database}').notes.findOne({{ _id: 1 }}).body");

    [Fact]
    public async Task MongoDb_IsPipedIntoRestic_ThenRestoredIntoANewDatabase_ThenOverTheSource()
    {
        SkipUnlessPossible();
        await using var container = new MongoDbBuilder("mongo:8.0").WithUsername("root").WithPassword("root-pw").Build();
        await container.StartAsync(Ct);
        await QueryAsync(container, Mongosh($"db.getSiblingDB('shop').notes.insertOne({{ _id: 1, body: '{Marker}' }})"));
        var (executor, dumper, options) = Agent(container, DbEngine.Mongodb);

        // « All databases »: listed by mongosh, admin, config and local left out; the password read in the container.
        await BackUpAsync(executor, ContainerSource(container, DbEngine.Mongodb, credentialsFromContainer: true));

        var target = ContainerSource(container, DbEngine.Mongodb, credentialsFromContainer: true);
        var restored = await RestoreAsync(dumper, options, target, "shop_restore_20261211", overwrite: false);
        restored.Succeeded.Should().BeTrue(restored.Message);
        restored.Bytes.Should().BePositive();
        (await QueryAsync(container, MongoBody("shop_restore_20261211"))).Should().Be(Marker);

        var again = await RestoreAsync(dumper, options, target, "shop_restore_20261211", overwrite: false);
        again.Succeeded.Should().BeFalse();
        again.Message.Should().Contain("already exists");

        await QueryAsync(container, Mongosh($"db.getSiblingDB('shop').notes.updateOne({{ _id: 1 }}, {{ $set: {{ body: '{Changed}' }} }})"));
        (await QueryAsync(container, MongoBody("shop"))).Should().Be(Changed);
        var overwritten = await RestoreAsync(dumper, options, target, "shop", overwrite: true);
        overwritten.Succeeded.Should().BeTrue(overwritten.Message);
        (await QueryAsync(container, MongoBody("shop"))).Should().Be(Marker);
    }

    [Fact]
    public async Task MongoDb_AWrongPassword_FailsTheRun_WithoutASnapshot()
    {
        SkipUnlessPossible();
        await using var container = new MongoDbBuilder("mongo:8.0").WithUsername("root").WithPassword("root-pw").Build();
        await container.StartAsync(Ct);
        var (executor, _, _) = Agent(container, DbEngine.Mongodb);
        var source = ContainerSource(container, DbEngine.Mongodb, credentialsFromContainer: false, "admin");
        source.Username = "root";
        source.HasPassword = true;
        var secrets = JobSecretsTests.Valid();
        secrets.DatabasePasswords[InstanceId.ToString()] = "wrong-pw-0642";

        var outcome = await executor.RunAsync(new BackupRequest(JobId, Guid.NewGuid(), [], []) { DatabaseSources = [source] }, new FakeSecrets(secrets), null, Ct);

        outcome.Failure.Should().Be(BackupFailure.Dump);
        outcome.ErrorMessage.Should().Contain("The dump of admin").And.NotContain("wrong-pw-0642");
        var listed = await ChildProcessRunner.RunAsync(
            new ChildProcessStart(ResticPath!, ["-r", Repository, "snapshots", "--json"], new Dictionary<string, string> { ["RESTIC_PASSWORD"] = JobSecretsTests.Password, ["RESTIC_CACHE_DIR"] = Path.Combine(_directory, "cache") }, TimeSpan.FromMinutes(1)),
            Ct);
        listed.StandardOutput.Trim().Should().Be("[]", "restic was stopped before the end of its input");
    }

    [Fact]
    public async Task Redis_ItsRdbFile_IsSaved_AndLoadsIntoANewRedis()
    {
        SkipUnlessPossible();
        await using var container = new RedisBuilder("redis:7.4-alpine").Build();
        await container.StartAsync(Ct);
        await QueryAsync(container, ["redis-cli", "SET", "bh:key", Marker]);
        await QueryAsync(container, ["redis-cli", "-n", "3", "SET", "bh:other", "db3"]);
        var (executor, _, _) = Agent(container, DbEngine.Redis);

        await BackUpAsync(executor, ContainerSource(container, DbEngine.Redis, credentialsFromContainer: false));

        // The manual restore: the RDB file read back from the snapshot, given to a new Redis as its dump.rdb.
        var rdb = Path.Combine(_directory, "dump.rdb");
        await DumpToFileAsync($"bh-db:{InstanceId:D}/_all", $"redis/{InstanceId:D}/_all.rdb", rdb);
        (await File.ReadAllBytesAsync(rdb, Ct)).Take(5).Should().Equal("REDIS"u8.ToArray());
        await using var restored = new RedisBuilder("redis:7.4-alpine").WithResourceMapping(await File.ReadAllBytesAsync(rdb, Ct), DotNet.Testcontainers.Builders.FilePath.Of("/data/dump.rdb")).Build();
        await restored.StartAsync(Ct);
        (await QueryAsync(restored, ["redis-cli", "GET", "bh:key"])).Should().Be(Marker);
        (await QueryAsync(restored, ["redis-cli", "-n", "3", "GET", "bh:other"])).Should().Be("db3", "the RDB file holds every numbered database");
    }

    private static async Task<string> SqliteAsync(string file, string sql)
    {
        var result = await ChildProcessRunner.RunAsync(new ChildProcessStart(Sqlite3, ["-batch", "-bail", file, sql], new Dictionary<string, string>(), TimeSpan.FromMinutes(1)), Ct);
        result.ExitCode.Should().Be(0, result.StandardError);
        return result.StandardOutput.Trim();
    }

    [Fact]
    public async Task Sqlite_AConsistentCopy_IsSaved_AndReadsAsANewDatabase()
    {
        SkipUnlessPossible(docker: false);
        var (executor, _, options) = Agent(null, DbEngine.Sqlite);
        var file = Path.Combine(Root, "app.db");
        await SqliteAsync(file, $"PRAGMA journal_mode=WAL; CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT); INSERT INTO notes VALUES (1, '{Marker}');");

        await BackUpAsync(executor, new DatabaseSource { InstanceId = InstanceId.ToString(), Engine = DbEngine.Sqlite, Mode = DbAccessMode.Local, FilePath = file });

        Directory.GetFiles(Path.Combine(options.Value.DataDirectory, "dumps")).Should().BeEmpty("the copy is deleted after the run");
        var restored = Path.Combine(_directory, "app_restore_20261211.db");
        await DumpToFileAsync($"bh-db:{InstanceId:D}/main", $"sqlite/{InstanceId:D}/main.sqlite", restored);
        (await SqliteAsync(restored, "PRAGMA integrity_check;")).Should().Be("ok");
        (await SqliteAsync(restored, "SELECT body FROM notes WHERE id = 1;")).Should().Be(Marker);
    }

    private sealed class FakeSecrets(GetJobSecretsResponse? response = null) : IJobSecretsClient
    {
        public Task<GetJobSecretsResponse> GetAsync(Guid jobId, Guid runId, CancellationToken cancellationToken) =>
            Task.FromResult(response ?? JobSecretsTests.Valid());
    }
}
