using System.Net;
using BackupHub.Contracts.V1;
using BackupHub.Domain.Databases;
using BackupHub.Infrastructure.Persistence;
using BackupHub.Server.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static BackupHub.Server.IntegrationTests.Infrastructure.JobTestKit;

namespace BackupHub.Server.IntegrationTests;

/// <summary>
/// Sub-step 06c: a job's Compose project source (F05) and its consistency mode (F04) name projects of its agent's last
/// Docker discovery; a source project's folder is within the agent's roots. The agent receives the project names only,
/// never a folder: it takes the folder from its own registry (SECURITY.md S10).
/// </summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class ComposeJobTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Records a discovery of the agent: <c>shop</c> in /srv/stacks/shop, <c>outside</c> in /opt, <c>nofolder</c> without folder.</summary>
    private static async Task DiscoveredAsync(ServerFactory factory, Guid agentId)
    {
        await using var scope = TestTenants.Scope(factory);
        var db = scope.ServiceProvider.GetRequiredService<BackupHubDbContext>();
        var tenantId = (await db.Agents.AsNoTracking().SingleAsync(a => a.Id == agentId, Ct)).TenantId;
        db.DockerDiscoveries.Add(DockerDiscovery.TryCreate(agentId, tenantId, DateTimeOffset.UtcNow, "29.0.0", false, [], [
            new Domain.Databases.DockerComposeProject("shop", "/srv/stacks/shop", 3),
            new Domain.Databases.DockerComposeProject("outside", "/opt/outside", 1),
            new Domain.Databases.DockerComposeProject("nofolder", null, 1),
        ])!);
        await db.SaveChangesAsync(Ct);
    }

    private static Task<HttpResponseMessage> PostJobAsync(ApiClient admin, Guid agentId, Guid destinationId, object[] sources, object? dockerConsistency = null) =>
        admin.PostAsync("/api/v1/jobs", new
        {
            agentId,
            destinationId,
            name = "Stack " + Guid.NewGuid().ToString("N")[..6],
            sources,
            excludes = Array.Empty<string>(),
            dockerConsistency,
        });

    [Fact]
    public async Task AComposeJob_IsStored_AndTheAgentGetsProjectNamesOnly()
    {
        await using var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        using var _admin = admin;
        using var agent = await AgentAsync(factory);
        var destination = await DestinationAsync(admin);
        await DiscoveredAsync(factory, agent.AgentId);

        using var created = await PostJobAsync(
            admin,
            agent.AgentId,
            destination,
            [new { type = "path", path = "/srv/volumes/shop" }, new { type = "compose", project = "shop", includeEnvFiles = false }],
            new { project = "shop", maxStopSeconds = 900 });

        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));
        var job = (await JsonOf(created)).GetProperty("job");
        var jobId = job.GetProperty("id").GetGuid();
        var read = await JsonOf(await admin.GetAsync($"/api/v1/jobs/{jobId}"));
        var source = read.GetProperty("sources")[1];
        source.GetProperty("type").GetString().Should().Be("compose");
        source.GetProperty("project").GetString().Should().Be("shop");
        source.GetProperty("includeEnvFiles").GetBoolean().Should().BeFalse();
        source.TryGetProperty("path", out _).Should().BeFalse();
        read.GetProperty("dockerConsistency").GetProperty("project").GetString().Should().Be("shop");
        read.GetProperty("dockerConsistency").GetProperty("maxStopSeconds").GetInt32().Should().Be(900);

        await using (var fake = await FakeAgent.ConnectAsync(factory, agent))
        {
            var call = admin.PostAsync($"/api/v1/jobs/{jobId}/run");
            var request = await fake.NextRequestAsync(ServerMessage.PayloadOneofCase.RunJobNow);
            await fake.AnswerAsync(new CommandResponse { CorrelationId = request.CorrelationId, Status = ResponseStatus.Ok, RunAccepted = new RunAccepted { RunId = Guid.CreateVersion7().ToString() } });
            (await call).StatusCode.Should().Be(HttpStatusCode.Accepted);

            var definition = request.RunJobNow.Job;
            definition.Sources[1].Compose.Should().Be(new ComposeProjectSource { Project = "shop", IncludeEnvFiles = false });
            definition.DockerConsistency.Should().Be(new DockerConsistency { Project = "shop", MaxStopSeconds = 900 });
            request.ToString().Should().NotContain("/srv/stacks/shop", "the agent takes the folder from its own registry");
        }

        // Removed by an update without it: the job stops nothing any more.
        using var updated = await admin.SendAsync(HttpMethod.Put, $"/api/v1/jobs/{jobId}", new
        {
            name = "Stack",
            enabled = true,
            sources = new object[] { new { type = "compose", project = "shop" } },
            excludes = Array.Empty<string>(),
        });
        updated.StatusCode.Should().Be(HttpStatusCode.OK, await updated.Content.ReadAsStringAsync(Ct));
        var after = await JsonOf(updated);
        (after.TryGetProperty("dockerConsistency", out var removed) ? removed.ValueKind : System.Text.Json.JsonValueKind.Null)
            .Should().Be(System.Text.Json.JsonValueKind.Null);
        after.GetProperty("sources")[0].GetProperty("includeEnvFiles").GetBoolean().Should().BeTrue("the .env files are included by default");
    }

    [Fact]
    public async Task UnknownProjects_OrFoldersOutsideTheRoots_AreRefused()
    {
        await using var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        using var _admin = admin;
        using var agent = await AgentAsync(factory);
        using var neighbour = await AgentAsync(factory, hostname: "neighbour");
        var destination = await DestinationAsync(admin);
        await DiscoveredAsync(factory, neighbour.AgentId);

        // The neighbour's discovery is not this agent's.
        using (var notDiscovered = await PostJobAsync(admin, agent.AgentId, destination, [new { type = "compose", project = "shop" }]))
        {
            notDiscovered.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await CodeOf(notDiscovered)).Should().Be("compose_project_unknown");
        }

        await DiscoveredAsync(factory, agent.AgentId);
        foreach (var (sources, consistency, refused) in new (object[] Sources, object? Consistency, string Refused)[]
        {
            ([new { type = "compose", project = "outside" }], null, "outside"),
            ([new { type = "compose", project = "nofolder" }], null, "nofolder"),
            ([new { type = "path", path = "/srv/data" }], new { project = "missing" }, "missing"),
        })
        {
            using var response = await PostJobAsync(admin, agent.AgentId, destination, sources, consistency);
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            var problem = await JsonOf(response);
            problem.GetProperty("code").GetString().Should().Be("compose_project_unknown");
            problem.GetProperty("projects").EnumerateArray().Select(p => p.GetString()).Should().Equal(refused);
        }

        // A project without folder can still be stopped: only its source needs the folder.
        using (var stopOnly = await PostJobAsync(admin, agent.AgentId, destination, [new { type = "path", path = "/srv/data" }], new { project = "nofolder" }))
        {
            stopOnly.StatusCode.Should().Be(HttpStatusCode.Created, await stopOnly.Content.ReadAsStringAsync(Ct));
        }

        using var invalid = await PostJobAsync(
            admin, agent.AgentId, destination, [new { type = "compose", project = "Shop; rm -rf /" }], new { project = "shop", maxStopSeconds = 30 });
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var errors = (await JsonOf(invalid)).GetProperty("errors");
        errors.TryGetProperty("sources", out _).Should().BeTrue();
        errors.TryGetProperty("dockerConsistency.maxStopSeconds", out _).Should().BeTrue();
    }
}
