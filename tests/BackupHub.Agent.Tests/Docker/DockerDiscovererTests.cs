using BackupHub.Agent.Configuration;
using BackupHub.Agent.Docker;
using BackupHub.Contracts.V1;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BackupHub.Agent.Tests.Docker;

/// <summary>
/// Phase 06, sub-step 06a-2 (F02): <c>DiscoverDocker</c> with fixed docker commands, no shell, refused when the
/// integration is disabled, and never a value of a container's environment variable. A script stands for docker.
/// </summary>
public sealed class DockerDiscovererTests : IDisposable
{
    private const string Secret = "s3cret-Value";

    private static readonly string PgId = new('1', 64);
    private static readonly string WebId = new('2', 64);
    private static readonly string RedisId = new('3', 64);
    private static readonly string EvilNameId = new('4', 64);
    private static readonly string EvilProjectId = new('5', 64);

    private readonly string _directory = Directory.CreateTempSubdirectory("bh-docker-").FullName;
    private readonly ListLogger<DockerDiscoverer> _logger = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Calls => Path.Combine(_directory, "calls");

    private string DataDirectory => Path.Combine(_directory, "data");

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static string Line(string id, string name, string image, string? project, string? workingDir, string ports, string variables) =>
        $"[\"{id}\",\"/{name}\",\"{image}\",{Json(project)},{Json(workingDir)},{ports},[{variables}]]";

    private static string Json(string? value) => value is null ? "null" : System.Text.Json.JsonSerializer.Serialize(value);

    /// <summary>
    /// The usual containers. The PostgreSQL line carries a variable value, as a CLI ignoring the template would: the
    /// agent must drop it.
    /// </summary>
    private static string[] UsualContainers() =>
    [
        Line(PgId, "shop-db-1", "postgres:17", "shop", "/srv/shop", """{"5432/tcp":{}}""", $"\"POSTGRES_PASSWORD={Secret}\",\"PATH\""),
        Line(WebId, "shop-web-1", "nginx:1.27", "shop", "/srv/shop", """{"80/tcp":{}}""", "\"PATH\""),
        Line(RedisId, "cache", "redis:7.4", null, null, "null", string.Empty),
        Line(EvilNameId, "x; rm -rf /", "mariadb:11", "shop", "/srv/shop", "null", "\"MARIADB_ROOT_PASSWORD\""),
        Line(EvilProjectId, "ok", "mysql:8", "$(reboot)", "/srv/x", "null", "\"MYSQL_ROOT_PASSWORD\""),
        "not json",
    ];

    /// <summary>Records each argument on its own line, then answers each command from its file.</summary>
    private string FakeDocker(string version = "echo 27.3.1", int versionExit = 0, string[]? ids = null, string[]? inspect = null, string extra = "")
    {
        File.WriteAllLines(Path.Combine(_directory, "ps.out"), ids ?? [PgId, WebId, RedisId, EvilNameId, EvilProjectId, "bad; rm -rf /"]);
        File.WriteAllLines(Path.Combine(_directory, "inspect.out"), inspect ?? UsualContainers());
        return FakeTool.Script(_directory, "docker", $"""
            echo "--- call" >> "{Calls}"
            for a in "$@"; do printf '%s\n' "$a" >> "{Calls}"; done
            {extra}
            case "$1" in
              version) {version}; exit {versionExit} ;;
              ps) /bin/cat "{_directory}/ps.out" ;;
              inspect) /bin/cat "{_directory}/inspect.out" ;;
            esac
            """);
    }

    private (DockerDiscoverer Discoverer, DiscoveredContainers Registry) Create(string? dockerPath, bool enabled = true, TimeSpan? timeout = null)
    {
        var settings = new AgentOptions { DataDirectory = DataDirectory };
        settings.Docker.Enabled = enabled;
        settings.Docker.Path = dockerPath;
        var options = Options.Create(settings);
        Directory.CreateDirectory(DataDirectory);
        var registry = new DiscoveredContainers(DataDirectory, NullLogger<DiscoveredContainers>.Instance);
        var cli = new DockerCli(options) { Timeout = timeout ?? DockerCli.DefaultTimeout };
        return (new DockerDiscoverer(options, cli, registry, _logger), registry);
    }

    private static async Task<CommandResponse> DiscoverAsync(DockerDiscoverer discoverer)
    {
        var response = new CommandResponse { CorrelationId = "c" };
        await discoverer.DiscoverAsync(response, Ct);
        return response;
    }

    [Fact]
    public async Task Discovery_ReportsDatabaseContainersAndComposeProjects()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        var (discoverer, registry) = Create(FakeDocker());
        using var _ = discoverer;

        var response = await DiscoverAsync(discoverer);

        response.Status.Should().Be(ResponseStatus.Ok);
        var result = response.DockerDiscovery;
        result.DockerVersion.Should().Be("27.3.1");
        result.Truncated.Should().BeFalse();
        result.Containers.Select(c => c.Name).Should().Equal("cache", "shop-db-1");
        var pg = result.Containers.Single(c => c.Name == "shop-db-1");
        pg.ContainerId.Should().Be(PgId);
        pg.Engine.Should().Be(DbEngine.Postgresql);
        pg.EngineVersion.Should().Be("17");
        pg.ComposeProject.Should().Be("shop");
        pg.Port.Should().Be(5432u);
        pg.HasCredentials.Should().BeTrue();
        var redis = result.Containers.Single(c => c.Name == "cache");
        redis.ComposeProject.Should().BeEmpty();
        redis.HasCredentials.Should().BeFalse();
        result.Projects.Should().ContainSingle();
        result.Projects[0].Name.Should().Be("shop");
        result.Projects[0].WorkingDir.Should().Be("/srv/shop");
        result.Projects[0].RunningContainers.Should().Be(2u);

        registry.All.Select(c => c.Id).Should().BeEquivalentTo([PgId, RedisId]);
        _logger.Messages.Should().Contain(m => m.Contains("3 containers left out", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NoValueOfAVariable_IsReportedStoredOrLogged()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        var (discoverer, _) = Create(FakeDocker());
        using var _d = discoverer;

        var response = await DiscoverAsync(discoverer);

        response.Status.Should().Be(ResponseStatus.Ok);
        response.ToString().Should().NotContain(Secret).And.NotContain("POSTGRES_PASSWORD");
        File.ReadAllText(Path.Combine(DataDirectory, DiscoveredContainers.FileName)).Should().NotContain(Secret);
        _logger.Messages.Should().NotContain(m => m.Contains(Secret, StringComparison.Ordinal));
    }

    [Fact]
    public async Task OnlyFixedCommands_AndCheckedIds_ReachDocker()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        var (discoverer, _) = Create(FakeDocker());
        using var _d = discoverer;

        await DiscoverAsync(discoverer);

        var calls = File.ReadAllText(Calls).Split("--- call\n", StringSplitOptions.RemoveEmptyEntries)
            .Select(c => c.TrimEnd('\n').Split('\n'))
            .ToList();
        calls.Should().HaveCount(3);
        calls[0].Should().Equal("version", "--format", "{{.Server.Version}}");
        calls[1].Should().Equal("ps", "--quiet", "--no-trunc");
        calls[2].Should().Equal(["inspect", "--type", "container", "--format", DockerCli.InspectFormat, PgId, WebId, RedisId, EvilNameId, EvilProjectId]);
    }

    [Fact]
    public async Task Disabled_IsRefused_WithoutRunningDocker()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        var (discoverer, registry) = Create(FakeDocker(), enabled: false);
        using var _ = discoverer;

        var response = await DiscoverAsync(discoverer);

        response.Status.Should().Be(ResponseStatus.ErrorDisabled);
        response.ResultCase.Should().Be(CommandResponse.ResultOneofCase.None);
        File.Exists(Calls).Should().BeFalse();
        registry.All.Should().BeEmpty();
    }

    [Fact]
    public async Task AnUnreachableDaemon_FailsAndKeepsThePreviousRegistry()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        var (discoverer, registry) = Create(FakeDocker());
        using var _ = discoverer;
        await DiscoverAsync(discoverer);
        FakeDocker(version: "echo 'Cannot connect to the Docker daemon' >&2", versionExit: 1);

        var response = await DiscoverAsync(discoverer);

        response.Status.Should().Be(ResponseStatus.ErrorInternal);
        response.Message.Should().Be("The Docker daemon could not be reached by the agent.");
        registry.All.Should().HaveCount(2);
    }

    [Fact]
    public async Task AMissingCli_IsReported()
    {
        var (discoverer, _) = Create(Path.Combine(_directory, "no-docker"));
        using var _d = discoverer;

        var response = await DiscoverAsync(discoverer);

        response.Status.Should().Be(ResponseStatus.ErrorInternal);
        response.Message.Should().Contain("docker.path");
    }

    [Fact]
    public async Task ASlowDaemon_TimesOut()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        var (discoverer, _) = Create(FakeDocker(extra: "/bin/sleep 10"), timeout: TimeSpan.FromMilliseconds(300));
        using var _d = discoverer;

        var response = await DiscoverAsync(discoverer);

        response.Status.Should().Be(ResponseStatus.ErrorInternal);
        response.Message.Should().Be("The Docker daemon did not answer in time.");
    }

    [Fact]
    public async Task ContainersGoneSinceList_AreOnlyMissing()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        var path = FakeDocker(inspect: [], extra: """[ "$1" = inspect ] && echo "Error: No such container: x" >&2 && exit 1""");
        var (discoverer, _) = Create(path);
        using var _d = discoverer;

        var response = await DiscoverAsync(discoverer);

        response.Status.Should().Be(ResponseStatus.Ok);
        response.DockerDiscovery.Containers.Should().BeEmpty();
    }

    [Fact]
    public async Task TheRegistry_IsReadBackAfterARestart_WithTheSameChecks()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        var (discoverer, _) = Create(FakeDocker());
        using var _d = discoverer;
        await DiscoverAsync(discoverer);
        var file = Path.Combine(DataDirectory, DiscoveredContainers.FileName);
        File.WriteAllText(file, File.ReadAllText(file).Replace("\"cache\"", "\"cache; rm -rf /\"", StringComparison.Ordinal));

        var reloaded = new DiscoveredContainers(DataDirectory, NullLogger<DiscoveredContainers>.Instance);

        reloaded.All.Select(c => c.Id).Should().Equal(PgId);
        reloaded.Find(PgId)!.Engine.Should().Be(DbEngine.Postgresql);
        reloaded.Find(RedisId).Should().BeNull();
    }

    [Fact]
    public void Parse_RefusesAnythingButTheExpectedArray()
    {
        DockerDiscoverer.Parse("[]").Should().BeNull();
        DockerDiscoverer.Parse("{}").Should().BeNull();
        DockerDiscoverer.Parse(Line("ABC", "db", "postgres", null, null, "null", string.Empty)).Should().BeNull();
        DockerDiscoverer.Parse(Line(PgId, "db", "postgres", null, "relative/dir", "null", string.Empty))!.WorkingDir.Should().BeEmpty();
    }
}
