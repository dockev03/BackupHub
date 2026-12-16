using System.Net;
using BackupHub.Application.Tenants;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Security;
using BackupHub.Infrastructure.Persistence;
using BackupHub.Server.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static BackupHub.Server.IntegrationTests.Infrastructure.JobTestKit;

namespace BackupHub.Server.IntegrationTests;

/// <summary>
/// Phase 04, sub-step 04b: backup jobs (CRUD without scheduling), the repository created with the first job of an
/// agent on a destination, and the destination's protection while jobs or repositories use it.
/// </summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class JobTests(PostgresFixture postgres)
{
    private static readonly object[] Srv = Paths("/srv");
    private static readonly object[] Photos = Paths("/srv/photos");
    private static readonly string[] Raw = ["*.raw"];
    private static readonly object[] Etc = Paths("/etc");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Endpoints_RequireASignedInUser_AndChangesAnAdministrator()
    {
        await using var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        var (viewer, _) = await SignedInAsync(factory, Roles.Viewer);
        using var anonymous = ApiClient.ForUrl(new Uri($"http://127.0.0.1:{factory.HttpPort}"));
        using var agent = await AgentAsync(factory);
        var destination = await DestinationAsync(admin);
        var id = (await JobAsync(admin, agent.AgentId, destination)).GetProperty("job").GetProperty("id").GetGuid();
        var path = $"/api/v1/jobs/{id}";

        foreach (var get in new[] { "/api/v1/jobs", path, "/api/v1/repositories" })
        {
            (await anonymous.GetAsync(get)).StatusCode.Should().Be(HttpStatusCode.Unauthorized, get);
            (await viewer.GetAsync(get)).StatusCode.Should().Be(HttpStatusCode.OK, get);
        }

        (await PostJobAsync(viewer, agent.AgentId, destination, "Autre")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await viewer.SendAsync(HttpMethod.Put, path, new { name = "x", enabled = true, sources = Srv })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await viewer.SendAsync(HttpMethod.Delete, path)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await viewer.PostAsync($"/api/v1/repositories/{Guid.NewGuid()}/reveal", new { code = "123456" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await anonymous.PostAsync("/api/v1/jobs", new { })).StatusCode.Should().BeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.BadRequest);
        admin.Dispose();
        viewer.Dispose();
    }

    [Fact]
    public async Task FirstJob_CreatesTheRepository_AndReturnsItsPasswordOnce()
    {
        await using var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        using var _admin = admin;
        using var agent = await AgentAsync(factory);
        var destination = await DestinationAsync(admin, rootFolder: "Sauvegardes/Maison");

        using var first = await PostJobAsync(admin, agent.AgentId, destination, "Documents", ["/srv/docs"], ["*.tmp"]);
        first.StatusCode.Should().Be(HttpStatusCode.Created);
        first.Headers.CacheControl!.NoStore.Should().BeTrue();
        var body = await JsonOf(first);
        var job = body.GetProperty("job");
        job.GetProperty("name").GetString().Should().Be("Documents");
        job.GetProperty("enabled").GetBoolean().Should().BeTrue();
        job.GetProperty("revision").GetInt32().Should().Be(1);
        job.GetProperty("excludes")[0].GetString().Should().Be("*.tmp");
        var source = job.GetProperty("sources").EnumerateArray().Should().ContainSingle().Subject;
        source.GetProperty("type").GetString().Should().Be("path");
        source.GetProperty("path").GetString().Should().Be("/srv/docs");
        var repository = body.GetProperty("repository");
        repository.GetProperty("path").GetString().Should().Be($"Sauvegardes/Maison/{agent.AgentId:D}");
        var password = repository.GetProperty("password").GetString()!;
        password.Should().HaveLength(43, "32 random bytes in base64url");

        // The second job of the pair reuses the repository: no password.
        var second = await JobAsync(admin, agent.AgentId, destination, "Photos", ["/srv/photos"]);
        second.GetProperty("repository").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);

        // Stored encrypted, listed without the password.
        await using (var scope = TestTenants.Scope(factory))
        {
            var stored = await scope.ServiceProvider.GetRequiredService<BackupHubDbContext>().Repositories.AsNoTracking().SingleAsync(Ct);
            stored.EncryptedPassword.Should().NotContain(password);
        }

        using var list = await admin.GetAsync("/api/v1/repositories");
        var listed = await list.Content.ReadAsStringAsync(Ct);
        listed.Should().Contain(agent.AgentId.ToString()).And.NotContain(password);
        (await AuditAsync(factory, AuditAction.RepositoryCreated)).Should().ContainSingle();
        (await AuditAsync(factory, AuditAction.JobCreated)).Should().HaveCount(2);
        factory.Logs.AllMessages.Should().NotContain(m => m.Contains(password, StringComparison.Ordinal));
    }

    [Fact]
    public async Task EachDestination_HasItsOwnRepository_PerAgent()
    {
        await using var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        using var _admin = admin;
        using var one = await AgentAsync(factory, hostname: "one");
        using var two = await AgentAsync(factory, hostname: "two");
        var drive = await DestinationAsync(admin);
        var other = await DestinationAsync(admin, name: "Autre");

        var a = (await JobAsync(admin, one.AgentId, drive)).GetProperty("repository").GetProperty("password").GetString();
        var b = (await JobAsync(admin, two.AgentId, drive)).GetProperty("repository").GetProperty("password").GetString();
        var c = (await JobAsync(admin, one.AgentId, other, "Autre")).GetProperty("repository").GetProperty("password").GetString();

        new[] { a, b, c }.Should().OnlyHaveUniqueItems();
    }

    [Theory]
    [InlineData("", "/srv/docs", "name")]
    [InlineData("Docs", "relative", "sources")]
    [InlineData("Docs", "/srv/../etc", "sources")]
    [InlineData("Docs", "/srv/", "sources")]
    public async Task Create_Invalid_IsRefused(string name, string source, string field)
    {
        await using var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        using var _admin = admin;
        using var agent = await AgentAsync(factory);
        var destination = await DestinationAsync(admin);

        using var response = await PostJobAsync(admin, agent.AgentId, destination, name, [source]);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await JsonOf(response)).GetProperty("errors").TryGetProperty(field, out _).Should().BeTrue();
        (await (await admin.GetAsync("/api/v1/repositories")).Content.ReadAsStringAsync(Ct)).Should().Be("[]", "nothing is created on refusal");
    }

    [Theory]
    [InlineData("volume")]
    [InlineData("PATH")]
    [InlineData(null)]
    public async Task Create_UnknownSourceType_IsRefused(string? type)
    {
        await using var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        using var _admin = admin;
        using var agent = await AgentAsync(factory);
        var destination = await DestinationAsync(admin);

        using var response = await admin.PostAsync("/api/v1/jobs", new { agentId = agent.AgentId, destinationId = destination, name = "Docs", sources = new[] { new { type, path = "/srv/docs" } } });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await JsonOf(response)).GetProperty("errors").GetProperty("sources")[0].GetString().Should().Contain("Unknown source type");
    }

    [Fact]
    public async Task Create_WithoutAgentOrDestination_IsRefused()
    {
        await using var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        using var _admin = admin;

        using var response = await admin.PostAsync("/api/v1/jobs", new { name = "Docs", sources = Srv });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var errors = (await JsonOf(response)).GetProperty("errors");
        errors.TryGetProperty("agentId", out _).Should().BeTrue();
        errors.TryGetProperty("destinationId", out _).Should().BeTrue();
    }

    [Fact]
    public async Task SourceOutsideTheAgentRoots_IsRefused_BySegment()
    {
        await using var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        using var _admin = admin;
        using var agent = await AgentAsync(factory, roots: ["/srv", "/home/alice"]);
        var destination = await DestinationAsync(admin);

        using var response = await PostJobAsync(admin, agent.AgentId, destination, sources: ["/srv/docs", "/srv2", "/etc"]);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await JsonOf(response);
        body.GetProperty("code").GetString().Should().Be("source_outside_roots");
        body.GetProperty("sources").EnumerateArray().Select(s => s.GetString()).Should().Equal("/srv2", "/etc");

        (await PostJobAsync(admin, agent.AgentId, destination, sources: ["/home/alice/photos", "/srv"])).StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task WindowsAgent_FollowsTheWindowsRules()
    {
        await using var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        using var _admin = admin;
        using var agent = await AgentAsync(factory, os: "windows", roots: ["D:\\Data"]);
        var destination = await DestinationAsync(admin);

        (await PostJobAsync(admin, agent.AgentId, destination, sources: ["/srv"])).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await PostJobAsync(admin, agent.AgentId, destination, sources: ["\\\\nas\\share"])).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await CodeOf(await PostJobAsync(admin, agent.AgentId, destination, sources: ["C:\\Data"]))).Should().Be("source_outside_roots");
        (await PostJobAsync(admin, agent.AgentId, destination, sources: ["d:\\data\\Photos"])).StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task Create_RefusesAnUnusableAgentOrDestination()
    {
        await using var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        using var _admin = admin;
        using var agent = await AgentAsync(factory);
        var connected = await DestinationAsync(admin);
        var pending = await DestinationAsync(admin, connected: false, name: "En attente");

        (await CodeOf(await PostJobAsync(admin, Guid.NewGuid(), connected))).Should().Be("agent_not_found");
        (await CodeOf(await PostJobAsync(admin, agent.AgentId, Guid.NewGuid()))).Should().Be("destination_not_found");
        using (var notConnected = await PostJobAsync(admin, agent.AgentId, pending))
        {
            notConnected.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await CodeOf(notConnected)).Should().Be("destination_not_connected");
        }

        (await admin.PostAsync($"/api/v1/agents/{agent.AgentId}/revoke", new { code = admin.Code() })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        using var revoked = await PostJobAsync(admin, agent.AgentId, connected);
        revoked.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await CodeOf(revoked)).Should().Be("agent_revoked");
    }

    [Fact]
    public async Task Names_AreUniquePerAgent_WithoutCase()
    {
        await using var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        using var _admin = admin;
        using var one = await AgentAsync(factory, hostname: "one");
        using var two = await AgentAsync(factory, hostname: "two");
        var destination = await DestinationAsync(admin);
        await JobAsync(admin, one.AgentId, destination, "Documents");

        using var taken = await PostJobAsync(admin, one.AgentId, destination, "documents");
        taken.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await CodeOf(taken)).Should().Be("name_taken");
        await JobAsync(admin, two.AgentId, destination, "Documents");
    }

    [Fact]
    public async Task Update_ChangesTheFields_AndTheRevision_ButNotTheTarget()
    {
        await using var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        using var _admin = admin;
        using var agent = await AgentAsync(factory);
        var destination = await DestinationAsync(admin);
        var id = (await JobAsync(admin, agent.AgentId, destination)).GetProperty("job").GetProperty("id").GetGuid();

        using var updated = await admin.SendAsync(HttpMethod.Put, $"/api/v1/jobs/{id}", new
        {
            name = "Photos",
            enabled = false,
            sources = Photos,
            excludes = Raw,
            agentId = Guid.NewGuid(),
            destinationId = Guid.NewGuid(),
        });

        updated.StatusCode.Should().Be(HttpStatusCode.OK);
        var job = await JsonOf(updated);
        job.GetProperty("name").GetString().Should().Be("Photos");
        job.GetProperty("enabled").GetBoolean().Should().BeFalse();
        job.GetProperty("revision").GetInt32().Should().Be(2);
        job.GetProperty("agentId").GetGuid().Should().Be(agent.AgentId);
        job.GetProperty("destinationId").GetGuid().Should().Be(destination);
        (await CodeOf(await admin.SendAsync(HttpMethod.Put, $"/api/v1/jobs/{id}", new { name = "Photos", enabled = true, sources = Etc }))).Should().Be("source_outside_roots");
        (await admin.SendAsync(HttpMethod.Put, $"/api/v1/jobs/{Guid.NewGuid()}", new { name = "x", enabled = true, sources = Srv })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await AuditAsync(factory, AuditAction.JobUpdated)).Single().GetDetails()["revision"].Should().Be("2");
    }

    [Fact]
    public async Task List_FiltersByAgent()
    {
        await using var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        using var _admin = admin;
        using var one = await AgentAsync(factory, hostname: "one");
        using var two = await AgentAsync(factory, hostname: "two");
        var destination = await DestinationAsync(admin);
        await JobAsync(admin, one.AgentId, destination, "B");
        await JobAsync(admin, one.AgentId, destination, "A");
        await JobAsync(admin, two.AgentId, destination, "C");

        (await JsonOf(await admin.GetAsync("/api/v1/jobs"))).EnumerateArray().Select(j => j.GetProperty("name").GetString()).Should().Equal("A", "B", "C");
        (await JsonOf(await admin.GetAsync($"/api/v1/jobs?agentId={one.AgentId}"))).GetArrayLength().Should().Be(2);
        (await JsonOf(await admin.GetAsync($"/api/v1/repositories?agentId={two.AgentId}"))).GetArrayLength().Should().Be(1);
    }

    [Fact]
    public async Task Delete_RemovesTheJob_AndKeepsTheRepository()
    {
        await using var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        using var _admin = admin;
        using var agent = await AgentAsync(factory);
        var destination = await DestinationAsync(admin);
        var id = (await JobAsync(admin, agent.AgentId, destination)).GetProperty("job").GetProperty("id").GetGuid();

        (await admin.SendAsync(HttpMethod.Delete, $"/api/v1/jobs/{id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await admin.GetAsync($"/api/v1/jobs/{id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await admin.SendAsync(HttpMethod.Delete, $"/api/v1/jobs/{id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await JsonOf(await admin.GetAsync("/api/v1/repositories"))).GetArrayLength().Should().Be(1);
        (await AuditAsync(factory, AuditAction.JobDeleted)).Should().ContainSingle();

        // A new job on the same pair finds the repository: no new password.
        (await JobAsync(admin, agent.AgentId, destination)).GetProperty("repository").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
    }

    [Fact]
    public async Task ADestination_UsedByAJob_OrHoldingARepository_IsProtected()
    {
        await using var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        using var _admin = admin;
        using var agent = await AgentAsync(factory);
        var destination = await DestinationAsync(admin);
        var id = (await JobAsync(admin, agent.AgentId, destination)).GetProperty("job").GetProperty("id").GetGuid();
        var path = $"/api/v1/destinations/{destination}";

        using (var inUse = await admin.PostAsync($"{path}/delete", new { code = admin.Code() }))
        {
            inUse.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await CodeOf(inUse)).Should().Be("destination_in_use");
        }

        (await admin.SendAsync(HttpMethod.Delete, $"/api/v1/jobs/{id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        using (var holding = await admin.PostAsync($"{path}/delete", new { code = admin.Code() }))
        {
            holding.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await CodeOf(holding)).Should().Be("destination_has_repositories");
        }

        // Renaming is fine, moving the folder would hide the repository.
        (await admin.SendAsync(HttpMethod.Patch, path, new { name = "Renommé", rootFolder = "BackupHub" })).StatusCode.Should().Be(HttpStatusCode.OK);
        using (var moved = await admin.SendAsync(HttpMethod.Patch, path, new { name = "Renommé", rootFolder = "Ailleurs" }))
        {
            moved.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await CodeOf(moved)).Should().Be("destination_has_repositories");
        }

        (await JsonOf(await admin.GetAsync(path))).GetProperty("rootFolder").GetString().Should().Be("BackupHub");
        (await AuditAsync(factory, AuditAction.DestinationDeleted)).Should().BeEmpty();

        // An unused destination is still deleted.
        var unused = await DestinationAsync(admin, name: "Libre");
        (await admin.PostAsync($"/api/v1/destinations/{unused}/delete", new { code = admin.Code() })).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task AnotherTenant_NeitherSeesNorUsesNorChangesJobs()
    {
        await using var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        using var _admin = admin;
        using var agent = await AgentAsync(factory);
        var destination = await DestinationAsync(admin);
        var created = await JobAsync(admin, agent.AgentId, destination);
        var id = created.GetProperty("job").GetProperty("id").GetGuid();
        var repositoryId = created.GetProperty("repository").GetProperty("id").GetGuid();

        var otherTenant = await TestTenants.CreateAsync(factory, "autre");
        var (foreign, foreignUser) = await SignedInAsync(factory, Roles.Admin, otherTenant);
        using var _foreign = foreign;
        using var foreignAgent = await AgentAsync(factory, tenantId: otherTenant);
        var foreignDestination = await DestinationAsync(foreign);

        (await JsonOf(await foreign.GetAsync("/api/v1/jobs"))).GetArrayLength().Should().Be(0);
        (await JsonOf(await foreign.GetAsync("/api/v1/repositories"))).GetArrayLength().Should().Be(0);
        (await foreign.GetAsync($"/api/v1/jobs/{id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await foreign.SendAsync(HttpMethod.Put, $"/api/v1/jobs/{id}", new { name = "x", enabled = true, sources = Srv })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await foreign.SendAsync(HttpMethod.Delete, $"/api/v1/jobs/{id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await foreign.PostAsync($"/api/v1/repositories/{repositoryId}/reveal", new { code = Totp.Code(foreignUser.AuthenticatorKey!) })).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Neither the agent nor the destination of another tenant can be referenced.
        (await CodeOf(await PostJobAsync(foreign, agent.AgentId, foreignDestination))).Should().Be("agent_not_found");
        (await CodeOf(await PostJobAsync(foreign, foreignAgent.AgentId, destination))).Should().Be("destination_not_found");
        (await JsonOf(await admin.GetAsync($"/api/v1/jobs/{id}"))).GetProperty("name").GetString().Should().Be("Documents");
    }
}
