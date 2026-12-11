using BackupHub.Agent.Configuration;
using BackupHub.Agent.Databases;
using BackupHub.Agent.Docker;
using BackupHub.Agent.Jobs;
using BackupHub.Agent.Processes;
using BackupHub.Contracts.V1;
using DotNet.Testcontainers.Containers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Testcontainers.MariaDb;
using Testcontainers.MySql;
using Testcontainers.PostgreSql;

namespace BackupHub.Agent.Tests.Databases;

/// <summary>
/// Sub-step 06a-3 (F01), real engines: MariaDB, MySQL and PostgreSQL containers (Testcontainers), credentials read in
/// the container, the dump run by <c>docker exec</c> and streamed by a real restic into a local repository, then read
/// back with <c>restic dump</c>. Linux only; skipped without the docker command line or restic
/// (<c>BACKUPHUB_TEST_RESTIC</c>, or <c>/usr/local/bin/restic</c> as the CI installs it).
/// </summary>
[Trait("Category", "RequiresDocker")]
public sealed class RealEngineDumpTests : IDisposable
{
    private const string Marker = "bh-marker-0642";
    private const string RepositoryPassword = "test-repository-password";
    private static readonly Guid JobId = Guid.Parse("0193c6a4-0000-7000-8000-000000000011");

    private readonly string _directory = Directory.CreateTempSubdirectory("bh-real-db-").FullName;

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

    private Dictionary<string, string> ResticEnvironment() => new(StringComparer.Ordinal)
    {
        ["RESTIC_PASSWORD"] = RepositoryPassword,
        ["RESTIC_CACHE_DIR"] = Path.Combine(_directory, "cache"),
    };

    private async Task<ChildProcessResult> ResticAsync(IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string>? extra = null, Action<string>? onLine = null)
    {
        var environment = ResticEnvironment();
        foreach (var (name, value) in extra ?? new Dictionary<string, string>())
        {
            environment[name] = value;
        }

        return await ChildProcessRunner.RunAsync(new ChildProcessStart(ResticPath!, ["-r", Repository, .. arguments], environment, TimeSpan.FromMinutes(5), onLine), Ct);
    }

    /// <summary>Plans the dumps like the agent, with the container in its registry and docker exec allowed.</summary>
    private async Task<DumpPlanning> PlanAsync(IContainer container, DbEngine engine, string? username = null)
    {
        var options = new AgentOptions { DataDirectory = Path.Combine(_directory, "data") };
        options.Docker.Enabled = true;
        options.Docker.AllowExec = true;
        var wrapped = Options.Create(options);
        var registry = new DiscoveredContainers();
        registry.Replace([new DiscoveredContainer(container.Id, "db", engine, string.Empty, 0, true)]);
        var dumper = new DatabaseDumper(wrapped, new DockerCli(wrapped), registry, new DatabaseTools(wrapped), NullLogger<DatabaseDumper>.Instance);
        var source = new DatabaseSource
        {
            InstanceId = Guid.NewGuid().ToString(),
            Engine = engine,
            Mode = DbAccessMode.DockerContainer,
            ContainerId = container.Id,
            CredentialsFromContainer = true,
            Username = username ?? string.Empty,
        };
        var target = DatabaseTarget.TryCreate(source, out var error);
        target.Should().NotBeNull(error);
        dumper.CheckLocally(target!).Should().BeNull();
        var planning = await dumper.PlanAsync(target!, null, Ct);
        planning.Error.Should().BeNull();
        return planning;
    }

    /// <summary>Streams each plan into the repository and returns what <c>restic dump</c> reads back, by database.</summary>
    private async Task<Dictionary<string, string>> BackUpAndReadAsync(DumpPlanning planning)
    {
        (await ResticAsync(["init"])).ExitCode.Should().Be(0);
        var request = new BackupRequest(JobId, Guid.NewGuid(), [], []);
        var contents = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var plan in planning.Plans)
        {
            var backup = await ResticAsync(["--json", .. BackupExecutor.DumpBackupArguments(request, plan, plan.Command)], plan.Command.Environment);
            backup.ExitCode.Should().Be(0, backup.StandardError);
            foreach (var secret in planning.Secrets)
            {
                backup.StandardError.Should().NotContain(secret, "restic and the client print no secret");
            }

            var lines = new List<string>();
            var dump = await ResticAsync(["dump", "--tag", plan.Tag, "latest", "/" + plan.FileName], onLine: lines.Add);
            dump.ExitCode.Should().Be(0, dump.StandardError);
            contents[plan.Database] = string.Join('\n', lines);
        }

        return contents;
    }

    [Fact]
    public async Task MariaDb_EachDatabase_IsStreamedIntoItsOwnSnapshot()
    {
        SkipUnlessPossible();
        await using var container = new MariaDbBuilder("mariadb:11.4").Build();
        await container.StartAsync(Ct);
        (await container.ExecScriptAsync($"CREATE TABLE notes (id INT PRIMARY KEY, body VARCHAR(64)); INSERT INTO notes VALUES (1, '{Marker}');", Ct)).ExitCode.Should().Be(0);

        var planning = await PlanAsync(container, DbEngine.Mariadb);

        // The image's user only sees its own database (Testcontainers names it "mariadb"); information_schema is left out.
        var database = planning.Plans.Should().ContainSingle().Subject.Database;
        database.Should().NotBe("information_schema");
        planning.Plans[0].Command.Arguments.Should().Contain("--user=mariadb");
        var contents = await BackUpAndReadAsync(planning);
        contents[database].Should().Contain("CREATE TABLE `notes`").And.Contain(Marker);
    }

    [Fact]
    public async Task MySql_TheAdministratorSeesEveryDatabase_SystemOnesLeftOut()
    {
        SkipUnlessPossible();
        await using var container = new MySqlBuilder("mysql:8.4").Build();
        await container.StartAsync(Ct);
        (await container.ExecScriptAsync($"CREATE TABLE notes (id INT PRIMARY KEY, body VARCHAR(64)); INSERT INTO notes VALUES (1, '{Marker}');", Ct)).ExitCode.Should().Be(0);

        var planning = await PlanAsync(container, DbEngine.Mysql, username: "root");

        planning.Plans.Select(p => p.Database).Should().Equal("test");
        var contents = await BackUpAndReadAsync(planning);
        contents["test"].Should().Contain(Marker);
    }

    [Fact]
    public async Task PostgreSql_DumpsTheRolesAndEachDatabase_InCustomFormat()
    {
        SkipUnlessPossible();
        await using var container = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await container.StartAsync(Ct);
        (await container.ExecScriptAsync($"CREATE ROLE reporting LOGIN; CREATE TABLE notes (id INT PRIMARY KEY, body TEXT); INSERT INTO notes VALUES (1, '{Marker}');", Ct)).ExitCode.Should().Be(0);

        var planning = await PlanAsync(container, DbEngine.Postgresql);

        planning.Plans.Select(p => p.Database).Should().Equal(DumpCommands.GlobalsName, "postgres");
        var contents = await BackUpAndReadAsync(planning);
        contents[DumpCommands.GlobalsName].Should().Contain("CREATE ROLE reporting");
        contents["postgres"].Should().StartWith("PGDMP", "pg_dump's custom format, for a selective restore");
    }
}
