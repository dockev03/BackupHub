using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BackupHub.Contracts.V1;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Security;
using BackupHub.Infrastructure.Persistence;
using BackupHub.Server.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BackupHub.Server.IntegrationTests;

/// <summary>
/// Phase 06, sub-step 06a-2 (F02): <c>POST /api/v1/agents/{id}/docker/discover</c> sends <c>DiscoverDocker</c> on the
/// agent's stream and keeps the last valid answer per agent; <c>GET /api/v1/agents/{id}/docker</c> reads it. A
/// disabled integration (<c>ERROR_DISABLED</c>) is a 409; every request that found the agent is audited.
/// </summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class DockerDiscoveryTests(PostgresFixture postgres)
{
    private static readonly string PgId = new('a', 64);
    private static readonly string RedisId = new('b', 64);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<ServerFactory> StartAsync(PostgresFixture postgres)
    {
        var factory = await ServerFactory.CreateAsync(postgres, new Dictionary<string, string?>
        {
            ["BackupHub:Ui:AllowInsecureHttp"] = "true",
            ["BackupHub:Ui:HttpsPort"] = string.Empty,
        });
        factory.StartKestrel();
        return factory;
    }

    private static async Task<ApiClient> SignedInAsync(ServerFactory factory, string role = Roles.Admin)
    {
        var user = await TestUsers.CreateAsync(factory, role);
        var client = ApiClient.ForUrl(new Uri($"http://127.0.0.1:{factory.HttpPort}"));
        await client.SignInAsync(user);
        return client;
    }

    private static string Url(Guid agentId) => $"/api/v1/agents/{agentId}/docker";

    private static string DiscoverUrl(Guid agentId) => Url(agentId) + "/discover";

    private static async Task<JsonElement> JsonOf(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    private static async Task<string?> CodeOf(HttpResponseMessage response) =>
        (await JsonOf(response)).TryGetProperty("code", out var code) ? code.GetString() : null;

    private static async Task<List<AuditEntry>> AuditAsync(ServerFactory factory)
    {
        await using var scope = TestTenants.Scope(factory);
        var db = scope.ServiceProvider.GetRequiredService<BackupHubDbContext>();
        return await db.AuditEntries.AsNoTracking().Where(e => e.Action == AuditAction.DockerDiscoveryRequested).ToListAsync(Ct);
    }

    private static CommandResponse Discovery(string correlationId, params DockerDatabaseContainer[] containers)
    {
        var response = new CommandResponse
        {
            CorrelationId = correlationId,
            Status = ResponseStatus.Ok,
            DockerDiscovery = new DockerDiscoveryResult { DockerVersion = "27.3.1" },
        };
        response.DockerDiscovery.Containers.AddRange(containers);
        response.DockerDiscovery.Projects.Add(new Contracts.V1.DockerComposeProject { Name = "shop", WorkingDir = "/srv/shop", RunningContainers = 2 });
        return response;
    }

    private static DockerDatabaseContainer Postgres(string name = "shop-db-1") => new()
    {
        ContainerId = PgId,
        Name = name,
        Image = "postgres:17",
        Engine = DbEngine.Postgresql,
        EngineVersion = "17",
        ComposeProject = "shop",
        Port = 5432,
        HasCredentials = true,
    };

    private static DockerDatabaseContainer Redis() => new()
    {
        ContainerId = RedisId,
        Name = "cache",
        Image = "redis:7.4",
        Engine = DbEngine.Redis,
        Port = 6379,
    };

    /// <summary>Starts a discovery, answers it with <paramref name="answer"/> and returns the HTTP response.</summary>
    private static async Task<HttpResponseMessage> DiscoverAsync(ApiClient client, FakeAgent agent, Guid agentId, Func<string, CommandResponse> answer)
    {
        var request = client.PostAsync(DiscoverUrl(agentId));
        var sent = await agent.NextRequestAsync(ServerMessage.PayloadOneofCase.DiscoverDocker);
        await agent.AnswerAsync(answer(sent.CorrelationId));
        return await request;
    }

    [Fact]
    public async Task Discover_StoresTheAnswer_WhichEveryUserCanRead()
    {
        await using var factory = await StartAsync(postgres);
        using var enrolled = await EnrolledTestAgent.EnrollAsync(factory);
        await using var agent = await FakeAgent.ConnectAsync(factory, enrolled);
        using var admin = await SignedInAsync(factory);
        using var viewer = await SignedInAsync(factory, Roles.Viewer);

        using (var before = await viewer.GetAsync(Url(enrolled.AgentId)))
        {
            before.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await CodeOf(before)).Should().Be("not_discovered");
        }

        using var response = await DiscoverAsync(admin, agent, enrolled.AgentId, id => Discovery(id, Postgres(), Redis()));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var read = await viewer.GetAsync(Url(enrolled.AgentId));
        read.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = await JsonOf(read);
        json.GetProperty("agentId").GetGuid().Should().Be(enrolled.AgentId);
        json.GetProperty("dockerVersion").GetString().Should().Be("27.3.1");
        json.GetProperty("truncated").GetBoolean().Should().BeFalse();
        var containers = json.GetProperty("containers").EnumerateArray().ToList();
        containers.Select(c => c.GetProperty("engine").GetString()).Should().Equal("postgresql", "redis");
        containers[0].GetProperty("containerId").GetString().Should().Be(PgId);
        containers[0].GetProperty("composeProject").GetString().Should().Be("shop");
        containers[0].GetProperty("engineVersion").GetString().Should().Be("17");
        containers[0].GetProperty("port").GetInt32().Should().Be(5432);
        containers[0].GetProperty("hasCredentials").GetBoolean().Should().BeTrue();
        containers[1].GetProperty("composeProject").ValueKind.Should().Be(JsonValueKind.Null);
        containers[1].GetProperty("engineVersion").ValueKind.Should().Be(JsonValueKind.Null);
        var project = json.GetProperty("projects").EnumerateArray().Should().ContainSingle().Subject;
        project.GetProperty("name").GetString().Should().Be("shop");
        project.GetProperty("workingDir").GetString().Should().Be("/srv/shop");
        project.GetProperty("runningContainers").GetInt32().Should().Be(2);

        var entry = (await AuditAsync(factory)).Should().ContainSingle().Subject;
        entry.Success.Should().BeTrue();
        entry.AgentId.Should().Be(enrolled.AgentId);
        entry.GetDetails()["result"].Should().Be("Discovered");
        entry.GetDetails()["containers"].Should().Be("2");
    }

    [Fact]
    public async Task ANewDiscovery_ReplacesThePreviousOne()
    {
        await using var factory = await StartAsync(postgres);
        using var enrolled = await EnrolledTestAgent.EnrollAsync(factory);
        await using var agent = await FakeAgent.ConnectAsync(factory, enrolled);
        using var admin = await SignedInAsync(factory);

        (await DiscoverAsync(admin, agent, enrolled.AgentId, id => Discovery(id, Postgres(), Redis()))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await DiscoverAsync(admin, agent, enrolled.AgentId, id => Discovery(id, Redis()))).StatusCode.Should().Be(HttpStatusCode.OK);

        var json = await JsonOf(await admin.GetAsync(Url(enrolled.AgentId)));
        json.GetProperty("containers").EnumerateArray().Select(c => c.GetProperty("name").GetString()).Should().Equal("cache");
    }

    [Fact]
    public async Task ADisabledIntegration_IsAConflict_AndAudited()
    {
        await using var factory = await StartAsync(postgres);
        using var enrolled = await EnrolledTestAgent.EnrollAsync(factory);
        await using var agent = await FakeAgent.ConnectAsync(factory, enrolled);
        using var admin = await SignedInAsync(factory);

        using var response = await DiscoverAsync(admin, agent, enrolled.AgentId, id => new CommandResponse
        {
            CorrelationId = id,
            Status = ResponseStatus.ErrorDisabled,
            Message = "The Docker integration is disabled in the agent's configuration.",
        });

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await CodeOf(response)).Should().Be("docker_disabled");
        (await admin.GetAsync(Url(enrolled.AgentId))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var entry = (await AuditAsync(factory)).Should().ContainSingle().Subject;
        entry.Success.Should().BeFalse();
        entry.GetDetails()["result"].Should().Be("DockerDisabled");
    }

    [Fact]
    public async Task ADockerFailure_IsABadGateway_WithTheAgentsMessage()
    {
        await using var factory = await StartAsync(postgres);
        using var enrolled = await EnrolledTestAgent.EnrollAsync(factory);
        await using var agent = await FakeAgent.ConnectAsync(factory, enrolled);
        using var admin = await SignedInAsync(factory);

        using var response = await DiscoverAsync(admin, agent, enrolled.AgentId, id => new CommandResponse
        {
            CorrelationId = id,
            Status = ResponseStatus.ErrorInternal,
            Message = "The Docker daemon could not be reached by the agent.",
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        var json = await JsonOf(response);
        json.GetProperty("code").GetString().Should().Be("docker_error");
        json.GetProperty("detail").GetString().Should().Be("The Docker daemon could not be reached by the agent.");
    }

    public static TheoryData<string> InvalidAnswers => new() { "bad-id", "malicious-name", "malicious-project", "unknown-engine", "port" };

    [Theory]
    [MemberData(nameof(InvalidAnswers))]
    public async Task AnAnswerBreakingTheRules_IsRefused_AndNotStored(string invalid)
    {
        await using var factory = await StartAsync(postgres);
        using var enrolled = await EnrolledTestAgent.EnrollAsync(factory);
        await using var agent = await FakeAgent.ConnectAsync(factory, enrolled);
        using var admin = await SignedInAsync(factory);
        var container = Postgres();
        switch (invalid)
        {
            case "bad-id": container.ContainerId = "abc"; break;
            case "malicious-name": container.Name = "db; rm -rf /"; break;
            case "malicious-project": container.ComposeProject = "$(reboot)"; break;
            case "unknown-engine": container.Engine = DbEngine.Unspecified; break;
            case "port": container.Port = 70000; break;
        }

        using var response = await DiscoverAsync(admin, agent, enrolled.AgentId, id => Discovery(id, container));

        response.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        (await CodeOf(response)).Should().Be("agent_error");
        (await admin.GetAsync(Url(enrolled.AgentId))).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task AnOfflineAgent_IsAConflict()
    {
        await using var factory = await StartAsync(postgres);
        using var enrolled = await EnrolledTestAgent.EnrollAsync(factory);
        using var admin = await SignedInAsync(factory);

        using var response = await admin.PostAsync(DiscoverUrl(enrolled.AgentId));

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await CodeOf(response)).Should().Be("agent_offline");
    }

    [Fact]
    public async Task OnlyAdministrators_MayAskForADiscovery()
    {
        await using var factory = await StartAsync(postgres);
        using var enrolled = await EnrolledTestAgent.EnrollAsync(factory);
        await using var agent = await FakeAgent.ConnectAsync(factory, enrolled);
        using var viewer = await SignedInAsync(factory, Roles.Viewer);

        using var response = await viewer.PostAsync(DiscoverUrl(enrolled.AgentId));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await agent.ShouldHaveReceivedNothingAsync("a viewer cannot reach the agent");
    }

    [Fact]
    public async Task AnUnknownAgentOrAnotherTenantsAgent_IsNotFound()
    {
        await using var factory = await StartAsync(postgres);
        var otherTenant = await TestTenants.CreateAsync(factory, "second");
        using var stranger = await EnrolledTestAgent.EnrollAsync(factory, otherTenant);
        await using var agent = await FakeAgent.ConnectAsync(factory, stranger);
        using var admin = await SignedInAsync(factory);

        (await admin.PostAsync(DiscoverUrl(Guid.NewGuid()))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await admin.PostAsync(DiscoverUrl(stranger.AgentId))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await admin.GetAsync(Url(stranger.AgentId))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        await agent.ShouldHaveReceivedNothingAsync("nothing is sent to another tenant's agent");
    }
}
