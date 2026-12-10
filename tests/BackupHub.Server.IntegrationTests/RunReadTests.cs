using System.Net;
using System.Text.Json;
using BackupHub.Domain.Jobs;
using BackupHub.Domain.Security;
using BackupHub.Infrastructure.Persistence;
using BackupHub.Server.IntegrationTests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using static BackupHub.Server.IntegrationTests.Infrastructure.JobTestKit;

namespace BackupHub.Server.IntegrationTests;

/// <summary>
/// Phase 04, sub-step 04d-2: reading the runs. <c>GET /api/v1/runs</c> (filtered by job and agent, latest first, paged by
/// an opaque token) and <c>GET /api/v1/runs/{id}</c>, open to every signed-in user, isolated by tenant (S19).
/// </summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class RunReadTests(PostgresFixture postgres)
{
    private static readonly DateTimeOffset Base = new(2026, 12, 10, 8, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task SeedAsync(ServerFactory factory, Guid? tenantId, params JobRun[] runs)
    {
        await using var scope = TestTenants.Scope(factory, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<BackupHubDbContext>();
        db.JobRuns.AddRange(runs);
        await db.SaveChangesAsync(Ct);
    }

    private static JobRun Run(Guid agentId, Guid jobId, DateTimeOffset startedAt, Guid? id = null) =>
        JobRun.Start(id ?? Guid.CreateVersion7(), jobId, agentId, RunTrigger.Manual, startedAt, startedAt);

    private static List<Guid> Ids(JsonElement page) => [.. page.GetProperty("items").EnumerateArray().Select(r => r.GetProperty("id").GetGuid())];

    private static string? Next(JsonElement page) =>
        page.GetProperty("nextPageToken") is { ValueKind: JsonValueKind.String } token ? token.GetString() : null;

    [Fact]
    public async Task ReadingRuns_IsOpenToEverySignedInUser_AndNotToAnonymous()
    {
        await using var factory = await StartAsync(postgres);
        var (viewer, _) = await SignedInAsync(factory, Roles.Viewer);
        using var _viewer = viewer;
        using var anonymous = ApiClient.ForUrl(new Uri($"http://127.0.0.1:{factory.HttpPort}"));
        using var agent = await AgentAsync(factory);
        var run = Run(agent.AgentId, Guid.NewGuid(), Base);
        await SeedAsync(factory, null, run);

        foreach (var url in new[] { "/api/v1/runs", $"/api/v1/runs/{run.Id}" })
        {
            (await anonymous.GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.Unauthorized, url);
            (await viewer.GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.OK, url);
        }
    }

    [Fact]
    public async Task Get_ReturnsTheRun_WithItsSummary_AndNotFoundForAnUnknownOne()
    {
        await using var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        using var _admin = admin;
        using var agent = await AgentAsync(factory);
        var jobId = Guid.NewGuid();
        var run = Run(agent.AgentId, jobId, Base);
        run.Finish(RunStatus.Succeeded, Base.AddSeconds(30), new RunSummary(new string('c', 64), 4, 1, 20, 2048, 100_000, 3_000), "a warning", Base.AddSeconds(30));
        await SeedAsync(factory, null, run);

        using var response = await admin.GetAsync($"/api/v1/runs/{run.Id}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await JsonOf(response);
        body.GetProperty("id").GetGuid().Should().Be(run.Id);
        body.GetProperty("jobId").GetGuid().Should().Be(jobId);
        body.GetProperty("agentId").GetGuid().Should().Be(agent.AgentId);
        body.GetProperty("trigger").GetString().Should().Be("Manual");
        body.GetProperty("status").GetString().Should().Be("Succeeded");
        body.GetProperty("startedAt").GetDateTimeOffset().Should().Be(Base);
        body.GetProperty("finishedAt").GetDateTimeOffset().Should().Be(Base.AddSeconds(30));
        body.GetProperty("snapshotId").GetString().Should().Be(new string('c', 64));
        body.GetProperty("filesNew").GetInt64().Should().Be(4);
        body.GetProperty("filesChanged").GetInt64().Should().Be(1);
        body.GetProperty("filesUnmodified").GetInt64().Should().Be(20);
        body.GetProperty("dataAddedBytes").GetInt64().Should().Be(2048);
        body.GetProperty("totalBytesProcessed").GetInt64().Should().Be(100_000);
        body.GetProperty("durationMs").GetInt64().Should().Be(3_000);
        body.GetProperty("errorMessage").GetString().Should().Be("a warning");

        (await admin.GetAsync($"/api/v1/runs/{Guid.NewGuid()}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task List_IsLatestFirst_AndEmptyWithoutRuns()
    {
        await using var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        using var _admin = admin;
        using var agent = await AgentAsync(factory);

        using (var empty = await admin.GetAsync("/api/v1/runs"))
        {
            var none = await JsonOf(empty);
            Ids(none).Should().BeEmpty();
            Next(none).Should().BeNull();
        }

        var oldest = Run(agent.AgentId, Guid.NewGuid(), Base);
        var middle = Run(agent.AgentId, Guid.NewGuid(), Base.AddHours(1));
        var latest = Run(agent.AgentId, Guid.NewGuid(), Base.AddHours(2));
        await SeedAsync(factory, null, middle, oldest, latest);

        using var response = await admin.GetAsync("/api/v1/runs");

        Ids(await JsonOf(response)).Should().Equal(latest.Id, middle.Id, oldest.Id);
    }

    [Fact]
    public async Task List_FiltersByJob_ByAgent_AndByBoth()
    {
        await using var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        using var _admin = admin;
        using var first = await AgentAsync(factory, hostname: "first");
        using var second = await AgentAsync(factory, hostname: "second");
        var jobA = Guid.NewGuid();
        var jobB = Guid.NewGuid();
        var a1 = Run(first.AgentId, jobA, Base);
        var a2 = Run(first.AgentId, jobA, Base.AddMinutes(1));
        var b1 = Run(first.AgentId, jobB, Base.AddMinutes(2));
        var c1 = Run(second.AgentId, jobA, Base.AddMinutes(3));
        await SeedAsync(factory, null, a1, a2, b1, c1);

        async Task<List<Guid>> Query(string query)
        {
            using var response = await admin.GetAsync($"/api/v1/runs?{query}");
            response.StatusCode.Should().Be(HttpStatusCode.OK, query);
            return Ids(await JsonOf(response));
        }

        (await Query($"jobId={jobA}")).Should().Equal(c1.Id, a2.Id, a1.Id);
        (await Query($"jobId={jobB}")).Should().Equal(b1.Id);
        (await Query($"agentId={first.AgentId}")).Should().Equal(b1.Id, a2.Id, a1.Id);
        (await Query($"agentId={second.AgentId}")).Should().Equal(c1.Id);
        (await Query($"jobId={jobA}&agentId={first.AgentId}")).Should().Equal(a2.Id, a1.Id);
        (await Query($"jobId={Guid.NewGuid()}")).Should().BeEmpty();

        using var malformed = await admin.GetAsync("/api/v1/runs?jobId=not-a-guid");
        malformed.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Pagination_WalksEveryRunOnce_EvenWhenSeveralStartAtTheSameInstant()
    {
        await using var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        using var _admin = admin;
        using var agent = await AgentAsync(factory);
        var jobId = Guid.NewGuid();
        // 9 runs on 3 instants: the order inside an instant comes from the id, and a page may end in the middle of one.
        var runs = Enumerable.Range(0, 9).Select(i => Run(agent.AgentId, jobId, Base.AddMinutes(i / 3))).ToArray();
        await SeedAsync(factory, null, runs);

        var seen = new List<Guid>();
        string? token = null;
        var pages = 0;
        do
        {
            var url = "/api/v1/runs?pageSize=4" + (token is null ? string.Empty : $"&pageToken={token}");
            using var response = await admin.GetAsync(url);
            response.StatusCode.Should().Be(HttpStatusCode.OK, url);
            var page = await JsonOf(response);
            seen.AddRange(Ids(page));
            token = Next(page);
            pages++;
            pages.Should().BeLessThan(10);
        }
        while (token is not null);

        pages.Should().Be(3);
        seen.Should().HaveCount(9).And.OnlyHaveUniqueItems();
        seen.Should().BeEquivalentTo(runs.Select(r => r.Id));
        using var all = await admin.GetAsync("/api/v1/runs?pageSize=200");
        seen.Should().Equal(Ids(await JsonOf(all)));
    }

    [Fact]
    public async Task APageThatEndsTheList_HasNoNextToken()
    {
        await using var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        using var _admin = admin;
        using var agent = await AgentAsync(factory);
        await SeedAsync(factory, null, Enumerable.Range(0, 4).Select(i => Run(agent.AgentId, Guid.NewGuid(), Base.AddMinutes(i))).ToArray());

        using var exact = await admin.GetAsync("/api/v1/runs?pageSize=4");
        using var more = await admin.GetAsync("/api/v1/runs?pageSize=3");

        Next(await JsonOf(exact)).Should().BeNull();
        Next(await JsonOf(more)).Should().NotBeNull();
    }

    [Fact]
    public async Task DefaultPageSize_Is50()
    {
        await using var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        using var _admin = admin;
        using var agent = await AgentAsync(factory);
        await SeedAsync(factory, null, Enumerable.Range(0, 51).Select(i => Run(agent.AgentId, Guid.NewGuid(), Base.AddSeconds(i))).ToArray());

        using var response = await admin.GetAsync("/api/v1/runs");

        var page = await JsonOf(response);
        Ids(page).Should().HaveCount(50);
        Next(page).Should().NotBeNull();
    }

    [Theory]
    [InlineData("pageSize=0", "pageSize")]
    [InlineData("pageSize=-3", "pageSize")]
    [InlineData("pageSize=201", "pageSize")]
    [InlineData("pageToken=garbage", "pageToken")]
    [InlineData("pageToken=MQ", "pageToken")]
    public async Task AnInvalidPageSizeOrToken_IsRefused(string query, string field)
    {
        await using var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        using var _admin = admin;

        using var response = await admin.GetAsync($"/api/v1/runs?{query}");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await JsonOf(response)).GetProperty("errors").TryGetProperty(field, out _).Should().BeTrue();
    }

    [Fact]
    public async Task AnotherTenant_NeitherSeesNorFiltersTheRuns()
    {
        await using var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        using var _admin = admin;
        var otherTenant = await TestTenants.CreateAsync(factory, "autre");
        var (foreign, _) = await SignedInAsync(factory, tenantId: otherTenant);
        using var _foreign = foreign;
        using var mine = await AgentAsync(factory, hostname: "mine");
        using var theirs = await AgentAsync(factory, tenantId: otherTenant, hostname: "theirs");
        var jobId = Guid.NewGuid();
        var myRun = Run(mine.AgentId, jobId, Base);
        var theirRun = Run(theirs.AgentId, jobId, Base.AddMinutes(1));
        await SeedAsync(factory, null, myRun);
        await SeedAsync(factory, otherTenant, theirRun);

        using var myList = await admin.GetAsync("/api/v1/runs");
        using var theirList = await foreign.GetAsync("/api/v1/runs");
        Ids(await JsonOf(myList)).Should().Equal(myRun.Id);
        Ids(await JsonOf(theirList)).Should().Equal(theirRun.Id);

        (await foreign.GetAsync($"/api/v1/runs/{myRun.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await admin.GetAsync($"/api/v1/runs/{theirRun.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Another tenant's agent id matches nothing, even with a job id both tenants share.
        using var byForeignAgent = await admin.GetAsync($"/api/v1/runs?agentId={theirs.AgentId}");
        Ids(await JsonOf(byForeignAgent)).Should().BeEmpty();
        using var byForeignAgentJob = await admin.GetAsync($"/api/v1/runs?jobId={jobId}&agentId={theirs.AgentId}");
        Ids(await JsonOf(byForeignAgentJob)).Should().BeEmpty();

        // A cursor taken in one tenant gives nothing from the other's rows.
        using var firstPage = await foreign.GetAsync("/api/v1/runs?pageSize=1");
        (await JsonOf(firstPage)).GetProperty("nextPageToken").ValueKind.Should().Be(JsonValueKind.Null);
    }
}
