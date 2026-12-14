using System.Net;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Security;
using BackupHub.Server.IntegrationTests.Infrastructure;
using static BackupHub.Server.IntegrationTests.Infrastructure.JobTestKit;

namespace BackupHub.Server.IntegrationTests;

/// <summary>
/// Phase 10, sub-step 10a-1: job templates (F40): the four built-in ones, the tenant's own, and their application to
/// agents or to a group, all or nothing.
/// </summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class JobTemplateTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static object Template(string name = "Dossiers", string root = "/srv") => new
    {
        name,
        description = "Un modèle",
        parameters = new[] { new { name = "root", defaultValue = root } },
        definition = new
        {
            sources = Paths("{root}/docs"),
            excludes = new[] { "{root}/docs/tmp" },
            schedule = new { cron = "0 3 * * *", timeZone = "Europe/Paris", catchUp = true },
            retention = new { keepDaily = 7 },
        },
    };

    private static async Task<Guid> GroupWithAsync(ApiClient admin, params Guid[] agents)
    {
        using var created = await admin.PostAsync("/api/v1/agent-groups", new { name = "Serveurs" });
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var id = (await JsonOf(created)).GetProperty("id").GetGuid();
        foreach (var agent in agents)
        {
            (await admin.SendAsync(HttpMethod.Put, $"/api/v1/agents/{agent}/groups", new { ids = new[] { id } })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        return id;
    }

    [Fact]
    public async Task Endpoints_RequireASignedInUser_AndChangesAnAdministrator()
    {
        await using var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        var (viewer, _) = await SignedInAsync(factory, Roles.Viewer);
        using var anonymous = ApiClient.ForUrl(new Uri($"http://127.0.0.1:{factory.HttpPort}"));
        using var _admin = admin;
        using var _viewer = viewer;
        using var created = await admin.PostAsync("/api/v1/job-templates", Template());
        var id = (await JsonOf(created)).GetProperty("id").GetGuid();
        var path = $"/api/v1/job-templates/{id}";

        foreach (var get in new[] { "/api/v1/job-templates", path })
        {
            (await anonymous.GetAsync(get)).StatusCode.Should().Be(HttpStatusCode.Unauthorized, get);
            (await viewer.GetAsync(get)).StatusCode.Should().Be(HttpStatusCode.OK, get);
        }

        (await viewer.PostAsync("/api/v1/job-templates", Template("Autre"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await viewer.SendAsync(HttpMethod.Put, path, Template("Autre"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await viewer.SendAsync(HttpMethod.Delete, path)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await viewer.PostAsync($"{path}/apply", new { })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task TheFourBuiltInTemplates_AreListedFirst_ReadOnly_AndNotChangeable()
    {
        await using var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        using var _admin = admin;
        (await admin.PostAsync("/api/v1/job-templates", Template("Zèbre"))).StatusCode.Should().Be(HttpStatusCode.Created);

        var list = (await JsonOf(await admin.GetAsync("/api/v1/job-templates"))).EnumerateArray().ToArray();

        list.Should().HaveCount(5);
        list.Take(4).Should().OnlyContain(t => t.GetProperty("builtIn").GetBoolean());
        list.Take(4).Select(t => t.GetProperty("key").GetString()).Should().BeEquivalentTo("docker-volumes", "container-databases", "windows-user-profile", "etc-folder");
        list[4].GetProperty("builtIn").GetBoolean().Should().BeFalse();
        var builtIn = list[0].GetProperty("id").GetGuid();
        (await admin.GetAsync($"/api/v1/job-templates/{builtIn}")).StatusCode.Should().Be(HttpStatusCode.OK);

        using var put = await admin.SendAsync(HttpMethod.Put, $"/api/v1/job-templates/{builtIn}", Template("Autre"));
        put.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await CodeOf(put)).Should().Be("template_builtin");
        using var delete = await admin.SendAsync(HttpMethod.Delete, $"/api/v1/job-templates/{builtIn}");
        delete.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await CodeOf(delete)).Should().Be("template_builtin");
    }

    [Fact]
    public async Task ATemplate_CanBeCreated_Changed_AndDeleted_WithAnAuditEntryEach()
    {
        await using var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        using var _admin = admin;

        using var created = await admin.PostAsync("/api/v1/job-templates", Template());
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var body = await JsonOf(created);
        var id = body.GetProperty("id").GetGuid();
        body.GetProperty("builtIn").GetBoolean().Should().BeFalse();
        body.GetProperty("parameters")[0].GetProperty("defaultValue").GetString().Should().Be("/srv");
        body.GetProperty("definition").GetProperty("sources")[0].GetProperty("path").GetString().Should().Be("{root}/docs");

        using var duplicate = await admin.PostAsync("/api/v1/job-templates", Template("DOSSIERS"));
        duplicate.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await CodeOf(duplicate)).Should().Be("template_name_taken");

        using var updated = await admin.SendAsync(HttpMethod.Put, $"/api/v1/job-templates/{id}", Template("Dossiers v2", "/data"));
        updated.StatusCode.Should().Be(HttpStatusCode.OK);
        (await JsonOf(updated)).GetProperty("parameters")[0].GetProperty("defaultValue").GetString().Should().Be("/data");

        (await admin.SendAsync(HttpMethod.Delete, $"/api/v1/job-templates/{id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await admin.GetAsync($"/api/v1/job-templates/{id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await admin.SendAsync(HttpMethod.Delete, $"/api/v1/job-templates/{id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        (await AuditAsync(factory, AuditAction.JobTemplateCreated)).Should().ContainSingle().Which.Target.Should().Be("Dossiers");
        (await AuditAsync(factory, AuditAction.JobTemplateUpdated)).Should().ContainSingle().Which.Target.Should().Be("Dossiers v2");
        (await AuditAsync(factory, AuditAction.JobTemplateDeleted)).Should().ContainSingle();
    }

    [Fact]
    public async Task AnInvalidTemplate_IsRefused_WithTheFieldsInError()
    {
        await using var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        using var _admin = admin;

        using var undeclared = await admin.PostAsync("/api/v1/job-templates", new { name = "x", parameters = Array.Empty<object>(), definition = new { sources = Paths("{nope}") } });
        undeclared.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await JsonOf(undeclared)).GetProperty("errors").TryGetProperty("definition", out _).Should().BeTrue();

        using var empty = await admin.PostAsync("/api/v1/job-templates", new { name = " ", definition = new { sources = Array.Empty<object>() } });
        empty.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await admin.PostAsync("/api/v1/job-templates", new { })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task ApplyingToAGroup_CreatesOneJobPerAgent_WithTheValues_AndReturnsThePasswordsOnce()
    {
        await using var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        using var _admin = admin;
        using var first = await AgentAsync(factory, roots: ["/srv", "/data"], hostname: "vps-01");
        using var second = await AgentAsync(factory, roots: ["/srv", "/data"], hostname: "vps-02");
        var destination = await DestinationAsync(admin);
        var group = await GroupWithAsync(admin, first.AgentId, second.AgentId);
        var template = (await JsonOf(await admin.PostAsync("/api/v1/job-templates", Template()))).GetProperty("id").GetGuid();

        using var response = await admin.PostAsync($"/api/v1/job-templates/{template}/apply", new { groupId = group, destinationId = destination, values = new { root = "/data" } });

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        var body = await JsonOf(response);
        var jobs = body.GetProperty("jobs").EnumerateArray().ToArray();
        jobs.Should().HaveCount(2);
        jobs.Select(j => j.GetProperty("agentId").GetGuid()).Should().BeEquivalentTo([first.AgentId, second.AgentId]);
        jobs.Should().OnlyContain(j => j.GetProperty("name").GetString() == "Dossiers");
        jobs.Should().OnlyContain(j => j.GetProperty("sources")[0].GetProperty("path").GetString() == "/data/docs");
        jobs.Should().OnlyContain(j => j.GetProperty("excludes")[0].GetString() == "/data/docs/tmp");
        jobs.Should().OnlyContain(j => j.GetProperty("schedule").GetProperty("cron").GetString() == "0 3 * * *");
        jobs.Should().OnlyContain(j => j.GetProperty("retention").GetProperty("keepDaily").GetInt32() == 7);
        var repositories = body.GetProperty("repositories").EnumerateArray().ToArray();
        repositories.Should().HaveCount(2);
        repositories.Should().OnlyContain(r => r.GetProperty("password").GetString()!.Length == 43);
        body.GetProperty("failures").GetArrayLength().Should().Be(0);

        (await JsonOf(await admin.GetAsync("/api/v1/jobs"))).GetArrayLength().Should().Be(2);
        (await AuditAsync(factory, AuditAction.JobTemplateApplied)).Should().ContainSingle().Which.Target.Should().Be("Dossiers");
        (await AuditAsync(factory, AuditAction.JobCreated)).Should().HaveCount(2);

        // The jobs are ordinary jobs: changing the template afterwards changes none of them.
        (await admin.SendAsync(HttpMethod.Put, $"/api/v1/job-templates/{template}", Template("Dossiers", "/srv"))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await JsonOf(await admin.GetAsync("/api/v1/jobs"))).EnumerateArray()
            .Should().OnlyContain(j => j.GetProperty("sources")[0].GetProperty("path").GetString() == "/data/docs");
    }

    [Fact]
    public async Task ApplyingToNamedAgents_UsesTheDefaults_AndACustomName()
    {
        await using var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        using var _admin = admin;
        using var agent = await AgentAsync(factory);
        var destination = await DestinationAsync(admin);
        var template = (await JsonOf(await admin.PostAsync("/api/v1/job-templates", Template()))).GetProperty("id").GetGuid();

        using var response = await admin.PostAsync($"/api/v1/job-templates/{template}/apply", new { agentIds = new[] { agent.AgentId }, destinationId = destination, name = "Docs du VPS", enabled = false });

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var job = (await JsonOf(response)).GetProperty("jobs")[0];
        job.GetProperty("name").GetString().Should().Be("Docs du VPS");
        job.GetProperty("enabled").GetBoolean().Should().BeFalse();
        job.GetProperty("sources")[0].GetProperty("path").GetString().Should().Be("/srv/docs");
    }

    [Fact]
    public async Task WhenOneAgentRefuses_NoJobIsCreated_AndEachRefusalIsExplained()
    {
        await using var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        using var _admin = admin;
        using var good = await AgentAsync(factory, roots: ["/srv"], hostname: "vps-01");
        using var narrow = await AgentAsync(factory, roots: ["/home"], hostname: "vps-02");
        var destination = await DestinationAsync(admin);
        var group = await GroupWithAsync(admin, good.AgentId, narrow.AgentId);
        var template = (await JsonOf(await admin.PostAsync("/api/v1/job-templates", Template()))).GetProperty("id").GetGuid();

        using var response = await admin.PostAsync($"/api/v1/job-templates/{template}/apply", new { groupId = group, destinationId = destination });

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var body = await JsonOf(response);
        body.GetProperty("code").GetString().Should().Be("template_apply_refused");
        var failure = body.GetProperty("failures").EnumerateArray().Should().ContainSingle().Subject;
        failure.GetProperty("agentId").GetGuid().Should().Be(narrow.AgentId);
        failure.GetProperty("code").GetString().Should().Be("source_outside_roots");
        (await JsonOf(await admin.GetAsync("/api/v1/jobs"))).GetArrayLength().Should().Be(0);
        (await JsonOf(await admin.GetAsync("/api/v1/repositories"))).GetArrayLength().Should().Be(0);
        (await AuditAsync(factory, AuditAction.JobTemplateApplied)).Should().BeEmpty();
    }

    [Fact]
    public async Task ARequestThatIsWrong_IsRefused_BeforeAnyCheck()
    {
        await using var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        using var _admin = admin;
        using var agent = await AgentAsync(factory);
        var destination = await DestinationAsync(admin);
        var emptyGroup = await GroupWithAsync(admin);
        var template = (await JsonOf(await admin.PostAsync("/api/v1/job-templates", new { name = "Requis", parameters = new[] { new { name = "root" } }, definition = new { sources = Paths("{root}") } }))).GetProperty("id").GetGuid();
        var apply = $"/api/v1/job-templates/{template}/apply";

        (await admin.PostAsync(apply, new { destinationId = destination })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await admin.PostAsync(apply, new { agentIds = new[] { agent.AgentId } })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await admin.PostAsync(apply, new { agentIds = new[] { agent.AgentId }, groupId = emptyGroup, destinationId = destination })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await admin.PostAsync(apply, new { groupId = emptyGroup, destinationId = destination, values = new { root = "/srv" } })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await admin.PostAsync(apply, new { groupId = Guid.NewGuid(), destinationId = destination })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await admin.PostAsync(apply, new { agentIds = new[] { Guid.NewGuid() }, destinationId = destination, values = new { root = "/srv" } })).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // The required parameter has no value.
        (await admin.PostAsync(apply, new { agentIds = new[] { agent.AgentId }, destinationId = destination })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await admin.PostAsync($"/api/v1/job-templates/{Guid.NewGuid()}/apply", new { agentIds = new[] { agent.AgentId }, destinationId = destination })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await JsonOf(await admin.GetAsync("/api/v1/jobs"))).GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task ANameAlreadyTakenOnOneAgent_RefusesTheWholeApplication()
    {
        await using var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        using var _admin = admin;
        using var first = await AgentAsync(factory, hostname: "vps-01");
        using var second = await AgentAsync(factory, hostname: "vps-02");
        var destination = await DestinationAsync(admin);
        await JobAsync(admin, second.AgentId, destination, "Dossiers");
        var template = (await JsonOf(await admin.PostAsync("/api/v1/job-templates", Template()))).GetProperty("id").GetGuid();

        using var response = await admin.PostAsync($"/api/v1/job-templates/{template}/apply", new { agentIds = new[] { first.AgentId, second.AgentId }, destinationId = destination });

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await JsonOf(response)).GetProperty("failures").EnumerateArray().Should().ContainSingle()
            .Which.GetProperty("code").GetString().Should().Be("name_taken");
        (await JsonOf(await admin.GetAsync($"/api/v1/jobs?agentId={first.AgentId}"))).GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task ATemplateOfAnotherTenant_IsNotFound_AndNotListed()
    {
        await using var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        using var _admin = admin;
        var id = (await JsonOf(await admin.PostAsync("/api/v1/job-templates", Template()))).GetProperty("id").GetGuid();
        var otherTenant = await TestTenants.CreateAsync(factory, "autre");
        var (foreign, _) = await SignedInAsync(factory, Roles.Admin, otherTenant);
        using var _foreign = foreign;

        (await JsonOf(await foreign.GetAsync("/api/v1/job-templates"))).GetArrayLength().Should().Be(4, "the built-in ones only");
        (await foreign.GetAsync($"/api/v1/job-templates/{id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await foreign.SendAsync(HttpMethod.Put, $"/api/v1/job-templates/{id}", Template("Autre"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await foreign.SendAsync(HttpMethod.Delete, $"/api/v1/job-templates/{id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await foreign.PostAsync($"/api/v1/job-templates/{id}/apply", new { })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await foreign.PostAsync("/api/v1/job-templates", Template())).StatusCode.Should().Be(HttpStatusCode.Created, "the name is free in another tenant");
    }
}
