using BackupHub.Domain.Databases;

namespace BackupHub.Domain.Tests.Databases;

/// <summary>Phase 06, sub-step 06a-2 (F02): the server checks an agent's discovery again before keeping it.</summary>
public sealed class DockerDiscoveryTests
{
    private static readonly Guid AgentId = Guid.Parse("0193c6a4-0000-7000-8000-000000000061");
    private static readonly Guid TenantId = Guid.Parse("0193c6a4-0000-7000-8000-000000000062");

    private static DockerDatabaseContainer Container(string id = "", string name = "db", string? project = "shop", int port = 5432, string? version = "17") =>
        new(id.Length == 0 ? new string('a', 64) : id, name, "postgres:17", DatabaseEngine.PostgreSql, version, project, port, true);

    private static DockerDiscovery? Create(IReadOnlyList<DockerDatabaseContainer> containers, IReadOnlyList<DockerComposeProject>? projects = null, string version = "27.3.1") =>
        DockerDiscovery.TryCreate(AgentId, TenantId, DateTimeOffset.UnixEpoch, version, false, containers, projects ?? [new DockerComposeProject("shop", "/srv/shop", 1)]);

    [Fact]
    public void AValidDiscovery_IsKept()
    {
        var discovery = Create([Container()]);

        discovery.Should().NotBeNull();
        discovery!.AgentId.Should().Be(AgentId);
        discovery.Containers.Should().ContainSingle();
        discovery.Projects.Should().ContainSingle();
    }

    public static TheoryData<DockerDatabaseContainer> InvalidContainers => new()
    {
        Container(id: "abc"),
        Container(id: new string('A', 64)),
        Container(name: "db; rm -rf /"),
        Container(name: "$(reboot)"),
        Container(name: "db\"x"),
        Container(project: "Shop"),
        Container(project: "`id`"),
        Container(port: 0),
        Container(port: 65536),
        Container(version: "17 && x"),
        Container() with { Engine = (DatabaseEngine)42 },
        Container() with { Image = "postgres;rm" },
    };

    [Theory]
    [MemberData(nameof(InvalidContainers))]
    public void AContainerBreakingTheRules_RefusesTheWholeDiscovery(DockerDatabaseContainer container)
    {
        Create([container]).Should().BeNull();
    }

    [Fact]
    public void DuplicatesAndBoundsAndProjects_AreChecked()
    {
        Create([Container(), Container()]).Should().BeNull();
        Create([.. Enumerable.Range(0, DockerDiscovery.MaxContainers + 1).Select(i => Container(id: i.ToString("x64", System.Globalization.CultureInfo.InvariantCulture)))]).Should().BeNull();
        Create([Container()], [new DockerComposeProject("shop", "relative", 1)]).Should().BeNull();
        Create([Container()], [new DockerComposeProject("shop", "/srv/\nshop", 1)]).Should().BeNull();
        Create([Container()], [new DockerComposeProject("shop", null, 1), new DockerComposeProject("shop", null, 1)]).Should().BeNull();
        Create([Container()], [new DockerComposeProject("shop", @"C:\stacks\shop", 1)]).Should().NotBeNull();
        Create([Container()], version: new string('1', DockerDiscovery.MaxVersionLength + 1)).Should().BeNull();
    }

    [Fact]
    public void ReplaceWith_TakesTheNewerFigures_OfTheSameAgentOnly()
    {
        var stored = Create([Container()])!;
        var newer = DockerDiscovery.TryCreate(AgentId, TenantId, DateTimeOffset.UnixEpoch.AddDays(1), "28.0.0", true, [], [])!;

        stored.ReplaceWith(newer);

        stored.DockerVersion.Should().Be("28.0.0");
        stored.Truncated.Should().BeTrue();
        stored.Containers.Should().BeEmpty();
        var other = DockerDiscovery.TryCreate(Guid.NewGuid(), TenantId, DateTimeOffset.UnixEpoch, "1", false, [], [])!;
        stored.Invoking(s => s.ReplaceWith(other)).Should().Throw<ArgumentException>();
    }
}
