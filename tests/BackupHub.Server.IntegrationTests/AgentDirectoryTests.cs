using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BackupHub.Contracts;
using BackupHub.Contracts.V1;
using BackupHub.Domain.Agents;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Security;
using BackupHub.Infrastructure.Persistence;
using BackupHub.Server.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using AgentEntity = BackupHub.Domain.Agents.Agent;

namespace BackupHub.Server.IntegrationTests;

/// <summary>
/// Phase 02, sub-step 02d: list, detail and rename of the agents, their presence, and the groups and tags (F44),
/// with the tenant isolation of S19.
/// </summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class AgentDirectoryTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<ApiClient> SignedInAsync(ServerFactory factory, string role = Roles.Admin)
    {
        var user = await TestUsers.CreateAsync(factory, role);
        var client = ApiClient.For(factory);
        await client.SignInAsync(user);
        return client;
    }

    private static async Task<Guid> SeedAgentAsync(ServerFactory factory, string hostname, string os = "linux", Guid? tenantId = null)
    {
        await using var scope = TestTenants.Scope(factory, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<BackupHubDbContext>();
        var description = AgentDescription.TryCreate(hostname, os, "Debian 13", "x64", "0.2.0", "restic 0.20.0", "rclone 1.76.0", out var error);
        description.Should().NotBeNull(error);
        var agent = AgentEntity.Enroll(Guid.CreateVersion7(), description!, DateTimeOffset.UtcNow);
        db.Agents.Add(agent);
        await db.SaveChangesAsync(Ct);
        return agent.Id;
    }

    private static async Task<Guid> SeedLabelAsync(ServerFactory factory, AgentLabelKind kind, string name, Guid? tenantId = null)
    {
        await using var scope = TestTenants.Scope(factory, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<BackupHubDbContext>();
        var label = AgentLabel.Create(Guid.CreateVersion7(), kind, name, "blue", DateTimeOffset.UtcNow);
        db.AgentLabels.Add(label);
        await db.SaveChangesAsync(Ct);
        return label.Id;
    }

    private static async Task<JsonElement> JsonOf(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    private static async Task<List<string>> NamesAsync(ApiClient client, string query = "")
    {
        using var response = await client.GetAsync($"/api/v1/agents{query}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await JsonOf(response)).EnumerateArray().Select(a => a.GetProperty("name").GetString()!).ToList();
    }

    private static async Task<List<AuditEntry>> AuditAsync(ServerFactory factory, AuditAction action)
    {
        await using var scope = TestTenants.Scope(factory);
        var db = scope.ServiceProvider.GetRequiredService<BackupHubDbContext>();
        return await db.AuditEntries.AsNoTracking().Where(e => e.Action == action).ToListAsync(Ct);
    }

    [Fact]
    public async Task List_RequiresASignedInUser_AndAViewerMayRead()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var anonymous = ApiClient.For(factory);
        using var viewer = await SignedInAsync(factory, Roles.Viewer);
        await SeedAgentAsync(factory, "vps-01");

        using (var response = await anonymous.GetAsync("/api/v1/agents"))
        {
            response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        (await NamesAsync(viewer)).Should().Equal("vps-01");
    }

    [Fact]
    public async Task Changes_AreForAdministrators()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var viewer = await SignedInAsync(factory, Roles.Viewer);
        var agentId = await SeedAgentAsync(factory, "vps-01");
        var labelId = await SeedLabelAsync(factory, AgentLabelKind.Group, "prod");

        var attempts = new (HttpMethod Method, string Path, object? Body)[]
        {
            (HttpMethod.Patch, $"/api/v1/agents/{agentId}", new { name = "x" }),
            (HttpMethod.Put, $"/api/v1/agents/{agentId}/groups", new { ids = new[] { labelId } }),
            (HttpMethod.Put, $"/api/v1/agents/{agentId}/tags", new { ids = Array.Empty<Guid>() }),
            (HttpMethod.Post, "/api/v1/agent-groups", new { name = "x" }),
            (HttpMethod.Patch, $"/api/v1/agent-groups/{labelId}", new { name = "x" }),
            (HttpMethod.Delete, $"/api/v1/agent-groups/{labelId}", null),
            (HttpMethod.Post, "/api/v1/agent-tags", new { name = "x" }),
        };
        foreach (var (method, path, body) in attempts)
        {
            using var response = await viewer.SendAsync(method, path, body);
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden, $"{method} {path}");
        }

        using var list = await viewer.GetAsync("/api/v1/agent-groups");
        list.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task List_IsSortedByName_AndOnlyHoldsTheTenantsAgents()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var admin = await SignedInAsync(factory);
        var other = await TestTenants.CreateAsync(factory, "other");
        await SeedAgentAsync(factory, "b-server");
        await SeedAgentAsync(factory, "a-server");
        var foreign = await SeedAgentAsync(factory, "foreign", tenantId: other);

        (await NamesAsync(admin)).Should().Equal("a-server", "b-server");
        using var detail = await admin.GetAsync($"/api/v1/agents/{foreign}");
        detail.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task List_FiltersByGroupTagStatusAndText()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var admin = await SignedInAsync(factory);
        var web = await SeedAgentAsync(factory, "web-01");
        var db = await SeedAgentAsync(factory, "db_01");
        await SeedAgentAsync(factory, "other");
        var prod = await SeedLabelAsync(factory, AgentLabelKind.Group, "prod");
        var critical = await SeedLabelAsync(factory, AgentLabelKind.Tag, "critical");

        (await admin.SendAsync(HttpMethod.Put, $"/api/v1/agents/{web}/groups", new { ids = new[] { prod } })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await admin.SendAsync(HttpMethod.Put, $"/api/v1/agents/{db}/groups", new { ids = new[] { prod } })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await admin.SendAsync(HttpMethod.Put, $"/api/v1/agents/{db}/tags", new { ids = new[] { critical } })).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await NamesAsync(admin, $"?group={prod}")).Should().Equal("db_01", "web-01");
        (await NamesAsync(admin, $"?tag={critical}")).Should().Equal("db_01");
        (await NamesAsync(admin, $"?group={prod}&tag={critical}")).Should().Equal("db_01");
        (await NamesAsync(admin, "?q=WEB")).Should().Equal("web-01");
        (await NamesAsync(admin, "?q=_")).Should().Equal("db_01"); // the underscore is not a wildcard
        (await NamesAsync(admin, "?q=%25")).Should().BeEmpty("the percent sign is not a wildcard");
        (await NamesAsync(admin, "?status=offline")).Should().HaveCount(3);
        (await NamesAsync(admin, "?status=online")).Should().BeEmpty();
        (await NamesAsync(admin, "?status=revoked")).Should().BeEmpty();
    }

    [Theory]
    [InlineData("?group=not-a-guid")]
    [InlineData("?tag=nope")]
    [InlineData("?status=sleeping")]
    public async Task List_WithBadFilters_IsRefused(string query)
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var admin = await SignedInAsync(factory);

        using var response = await admin.GetAsync($"/api/v1/agents{query}");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task List_ShowsTheGroupsAndTagsOfEachAgent_AndTheDetailTheRest()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var admin = await SignedInAsync(factory);
        var agentId = await SeedAgentAsync(factory, "web-01");
        var prod = await SeedLabelAsync(factory, AgentLabelKind.Group, "prod");
        var critical = await SeedLabelAsync(factory, AgentLabelKind.Tag, "critical");
        await admin.SendAsync(HttpMethod.Put, $"/api/v1/agents/{agentId}/groups", new { ids = new[] { prod } });
        await admin.SendAsync(HttpMethod.Put, $"/api/v1/agents/{agentId}/tags", new { ids = new[] { critical } });

        using var response = await admin.GetAsync($"/api/v1/agents/{agentId}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = await JsonOf(response);
        var summary = json.GetProperty("summary");
        summary.GetProperty("presence").GetString().Should().Be("Offline");
        summary.GetProperty("os").GetString().Should().Be("linux");
        summary.GetProperty("groups").EnumerateArray().Select(g => g.GetProperty("name").GetString()).Should().Equal("prod");
        summary.GetProperty("tags").EnumerateArray().Select(g => g.GetProperty("name").GetString()).Should().Equal("critical");
        json.GetProperty("resticVersion").GetString().Should().Be("restic 0.20.0");
        json.GetProperty("osVersion").GetString().Should().Be("Debian 13");
        json.GetProperty("certificate").ValueKind.Should().Be(JsonValueKind.Null, "a seeded agent has no certificate");
    }

    [Fact]
    public async Task Presence_FollowsTheStream_ThenTheRevocation_AndTheDetailShowsTheCertificate()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres, new Dictionary<string, string?>
        {
            ["BackupHub:Ui:AllowInsecureHttp"] = "true",
            ["BackupHub:Ui:HttpsPort"] = string.Empty,
        });
        factory.StartKestrel();
        using var agent = await EnrolledTestAgent.EnrollAsync(factory);
        var user = await TestUsers.CreateAsync(factory, Roles.Admin);
        using var admin = ApiClient.ForUrl(new Uri($"http://127.0.0.1:{factory.HttpPort}"));
        await admin.SignInAsync(user);

        async Task<string> PresenceAsync()
        {
            using var response = await admin.GetAsync($"/api/v1/agents/{agent.AgentId}");
            return (await JsonOf(response)).GetProperty("summary").GetProperty("presence").GetString()!;
        }

        (await PresenceAsync()).Should().Be("Offline");

        using var client = AgentChannelClient.Create("127.0.0.1", factory.AgentsPort, agent.CaFingerprint, agent.Certificate);
        var call = client.Gateway.Connect(cancellationToken: Ct);
        await call.RequestStream.WriteAsync(
            new AgentMessage
            {
                Hello = new Hello
                {
                    ProtocolVersion = AgentProtocol.Version,
                    Info = new AgentInfo { Hostname = "vps-01", Os = "linux", OsVersion = "Debian 13", Arch = "x64", AgentVersion = "0.2.1" },
                    ScheduleRevision = FakeAgent.NoJobsScheduleRevision,
                },
            },
            Ct);
        (await call.ResponseStream.MoveNext(Ct)).Should().BeTrue();

        (await PresenceAsync()).Should().Be("Online");
        using (var detail = await admin.GetAsync($"/api/v1/agents/{agent.AgentId}"))
        {
            var certificate = (await JsonOf(detail)).GetProperty("certificate");
            certificate.GetProperty("thumbprint").GetString().Should().Be(agent.Certificate.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256));
            certificate.GetProperty("notAfter").GetDateTimeOffset().Should().BeAfter(DateTimeOffset.UtcNow);
        }

        using (var revoke = await admin.PostAsync($"/api/v1/agents/{agent.AgentId}/revoke", new { code = admin.Code() }))
        {
            revoke.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        (await PresenceAsync()).Should().Be("Revoked");
        using var revoked = await admin.GetAsync($"/api/v1/agents/{agent.AgentId}");
        (await JsonOf(revoked)).GetProperty("certificate").ValueKind.Should().Be(JsonValueKind.Null);
        (await NamesAsync(admin, "?status=revoked")).Should().Equal("vps-01");
    }

    [Fact]
    public async Task Rename_TrimsTheName_AndIsAudited()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var admin = await SignedInAsync(factory);
        var agentId = await SeedAgentAsync(factory, "vps-01");

        using var response = await admin.SendAsync(HttpMethod.Patch, $"/api/v1/agents/{agentId}", new { name = "  Serveur web  " });

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await NamesAsync(admin)).Should().Equal("Serveur web");
        var audit = (await AuditAsync(factory, AuditAction.AgentRenamed)).Should().ContainSingle().Which;
        audit.AgentId.Should().Be(agentId);
        audit.Details.Should().Contain("from", "vps-01").And.Contain("to", "Serveur web");

        using var again = await admin.SendAsync(HttpMethod.Patch, $"/api/v1/agents/{agentId}", new { name = "Serveur web" });
        again.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await AuditAsync(factory, AuditAction.AgentRenamed)).Should().HaveCount(1, "renaming to the same name changes nothing");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a\u0007b")]
    public async Task Rename_WithAnInvalidName_IsRefused(string name)
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var admin = await SignedInAsync(factory);
        var agentId = await SeedAgentAsync(factory, "vps-01");

        using var response = await admin.SendAsync(HttpMethod.Patch, $"/api/v1/agents/{agentId}", new { name });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await NamesAsync(admin)).Should().Equal("vps-01");
    }

    [Fact]
    public async Task Rename_AnAgentOfAnotherTenant_IsNotFound()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var admin = await SignedInAsync(factory);
        var other = await TestTenants.CreateAsync(factory, "other");
        var foreign = await SeedAgentAsync(factory, "foreign", tenantId: other);

        using var response = await admin.SendAsync(HttpMethod.Patch, $"/api/v1/agents/{foreign}", new { name = "mine" });

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Labels_AreCreatedUpdatedAndDeleted_WithAudit()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var admin = await SignedInAsync(factory);

        using var created = await admin.PostAsync("/api/v1/agent-groups", new { name = "  Production ", color = "Orange" });
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var label = await JsonOf(created);
        var id = label.GetProperty("id").GetGuid();
        label.GetProperty("name").GetString().Should().Be("Production");
        label.GetProperty("color").GetString().Should().Be("orange");

        using var updated = await admin.SendAsync(HttpMethod.Patch, $"/api/v1/agent-groups/{id}", new { name = "Prod", color = "red" });
        updated.StatusCode.Should().Be(HttpStatusCode.OK);
        (await JsonOf(updated)).GetProperty("color").GetString().Should().Be("red");

        using var deleted = await admin.SendAsync(HttpMethod.Delete, $"/api/v1/agent-groups/{id}");
        deleted.StatusCode.Should().Be(HttpStatusCode.NoContent);
        using var list = await admin.GetAsync("/api/v1/agent-groups");
        (await JsonOf(list)).GetArrayLength().Should().Be(0);

        (await AuditAsync(factory, AuditAction.AgentLabelCreated)).Should().ContainSingle().Which.Details.Should().Contain("kind", "Group");
        (await AuditAsync(factory, AuditAction.AgentLabelUpdated)).Should().ContainSingle();
        (await AuditAsync(factory, AuditAction.AgentLabelDeleted)).Should().ContainSingle();
    }

    [Fact]
    public async Task Labels_RefuseADuplicateName_ButAGroupAndATagMayShareOne()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var admin = await SignedInAsync(factory);
        (await admin.PostAsync("/api/v1/agent-groups", new { name = "Prod" })).StatusCode.Should().Be(HttpStatusCode.Created);

        using var duplicate = await admin.PostAsync("/api/v1/agent-groups", new { name = "prod" });
        using var tag = await admin.PostAsync("/api/v1/agent-tags", new { name = "Prod" });
        using var other = await admin.PostAsync("/api/v1/agent-groups", new { name = "Dev" });
        var devId = (await JsonOf(other)).GetProperty("id").GetGuid();
        using var rename = await admin.SendAsync(HttpMethod.Patch, $"/api/v1/agent-groups/{devId}", new { name = "PROD" });

        duplicate.StatusCode.Should().Be(HttpStatusCode.Conflict);
        tag.StatusCode.Should().Be(HttpStatusCode.Created);
        rename.StatusCode.Should().Be(HttpStatusCode.Conflict);
        using var list = await admin.GetAsync("/api/v1/agent-groups");
        (await JsonOf(list)).EnumerateArray().Select(g => g.GetProperty("name").GetString()).Should().Equal("Dev", "Prod");
    }

    [Theory]
    [InlineData("", "blue")]
    [InlineData("x", "#ff0000")]
    [InlineData("x", "purple")]
    public async Task Labels_WithAnInvalidNameOrColour_AreRefused(string name, string color)
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var admin = await SignedInAsync(factory);

        using var response = await admin.PostAsync("/api/v1/agent-tags", new { name, color });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Labels_AreLimitedPerKind()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var admin = await SignedInAsync(factory);
        await using (var scope = TestTenants.Scope(factory))
        {
            var db = scope.ServiceProvider.GetRequiredService<BackupHubDbContext>();
            for (var i = 0; i < AgentLabel.MaxPerKind; i++)
            {
                db.AgentLabels.Add(AgentLabel.Create(Guid.CreateVersion7(), AgentLabelKind.Tag, $"tag-{i}", null, DateTimeOffset.UtcNow));
            }

            await db.SaveChangesAsync(Ct);
        }

        using var tooMany = await admin.PostAsync("/api/v1/agent-tags", new { name = "one more" });
        using var group = await admin.PostAsync("/api/v1/agent-groups", new { name = "still fine" });

        tooMany.StatusCode.Should().Be(HttpStatusCode.Conflict);
        group.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task Assign_ReplacesTheListOfTheAgent_AndDeletingALabelTakesItOffTheAgents()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var admin = await SignedInAsync(factory);
        var agentId = await SeedAgentAsync(factory, "web-01");
        var one = await SeedLabelAsync(factory, AgentLabelKind.Group, "one");
        var two = await SeedLabelAsync(factory, AgentLabelKind.Group, "two");

        (await admin.SendAsync(HttpMethod.Put, $"/api/v1/agents/{agentId}/groups", new { ids = new[] { one, two, one } })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await GroupNamesAsync(admin, agentId)).Should().Equal("one", "two");

        (await admin.SendAsync(HttpMethod.Put, $"/api/v1/agents/{agentId}/groups", new { ids = new[] { two } })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await GroupNamesAsync(admin, agentId)).Should().Equal("two");

        (await admin.SendAsync(HttpMethod.Delete, $"/api/v1/agent-groups/{two}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await GroupNamesAsync(admin, agentId)).Should().BeEmpty();
        (await AuditAsync(factory, AuditAction.AgentLabelDeleted)).Should().ContainSingle().Which.Details.Should().Contain("agents", "1");
        (await AuditAsync(factory, AuditAction.AgentLabelsAssigned)).Should().HaveCount(2, "the unchanged duplicate-free list is not a change");
    }

    [Fact]
    public async Task Assign_RefusesUnknownLabels_ALabelOfTheOtherKind_AndOtherTenants()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var admin = await SignedInAsync(factory);
        var other = await TestTenants.CreateAsync(factory, "other");
        var agentId = await SeedAgentAsync(factory, "web-01");
        var foreignAgent = await SeedAgentAsync(factory, "foreign", tenantId: other);
        var tag = await SeedLabelAsync(factory, AgentLabelKind.Tag, "tag");
        var foreignGroup = await SeedLabelAsync(factory, AgentLabelKind.Group, "foreign group", other);

        foreach (var id in new[] { Guid.NewGuid(), tag, foreignGroup })
        {
            using var response = await admin.SendAsync(HttpMethod.Put, $"/api/v1/agents/{agentId}/groups", new { ids = new[] { id } });
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, id.ToString());
        }

        using var foreign = await admin.SendAsync(HttpMethod.Put, $"/api/v1/agents/{foreignAgent}/tags", new { ids = new[] { tag } });
        foreign.StatusCode.Should().Be(HttpStatusCode.NotFound);
        using var missingBody = await admin.SendAsync(HttpMethod.Put, $"/api/v1/agents/{agentId}/groups", new { });
        missingBody.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var otherTenantLabel = await admin.SendAsync(HttpMethod.Delete, $"/api/v1/agent-groups/{foreignGroup}");
        otherTenantLabel.StatusCode.Should().Be(HttpStatusCode.NotFound);
        using var wrongKind = await admin.SendAsync(HttpMethod.Delete, $"/api/v1/agent-groups/{tag}");
        wrongKind.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task LabelList_ShowsHowManyAgentsCarryEach_AndOnlyTheTenantsLabels()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var admin = await SignedInAsync(factory);
        var other = await TestTenants.CreateAsync(factory, "other");
        var one = await SeedAgentAsync(factory, "one");
        var two = await SeedAgentAsync(factory, "two");
        var prod = await SeedLabelAsync(factory, AgentLabelKind.Group, "prod");
        await SeedLabelAsync(factory, AgentLabelKind.Group, "foreign", other);
        await admin.SendAsync(HttpMethod.Put, $"/api/v1/agents/{one}/groups", new { ids = new[] { prod } });
        await admin.SendAsync(HttpMethod.Put, $"/api/v1/agents/{two}/groups", new { ids = new[] { prod } });

        using var list = await admin.GetAsync("/api/v1/agent-groups");

        var groups = (await JsonOf(list)).EnumerateArray().ToList();
        groups.Should().ContainSingle();
        groups[0].GetProperty("agentCount").GetInt32().Should().Be(2);
    }

    private static async Task<List<string>> GroupNamesAsync(ApiClient client, Guid agentId)
    {
        using var response = await client.GetAsync($"/api/v1/agents/{agentId}");
        return (await JsonOf(response)).GetProperty("summary").GetProperty("groups").EnumerateArray().Select(g => g.GetProperty("name").GetString()!).ToList();
    }
}
