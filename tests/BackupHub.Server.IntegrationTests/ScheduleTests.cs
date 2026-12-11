using System.Diagnostics;
using System.Net;
using System.Text.Json;
using BackupHub.Contracts.V1;
using BackupHub.Server.IntegrationTests.Infrastructure;
using Google.Protobuf;
using static BackupHub.Server.IntegrationTests.Infrastructure.JobTestKit;

namespace BackupHub.Server.IntegrationTests;

/// <summary>
/// Phase 05, sub-step 05a-1: the schedule and the retention of a job, validated with Cronos, the preview of the next
/// runs, and <c>SyncSchedule</c> sent to the agent at connection and after each change of one of its jobs.
/// </summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class ScheduleTests(PostgresFixture postgres)
{
    private static readonly object[] Docs = Paths("/srv/docs");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record Setup(ServerFactory Factory, ApiClient Admin, EnrolledTestAgent Agent, Guid Destination) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Admin.Dispose();
            Agent.Dispose();
            await Factory.DisposeAsync();
        }
    }

    private async Task<Setup> SetupAsync()
    {
        var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        var agent = await AgentAsync(factory);
        return new Setup(factory, admin, agent, await DestinationAsync(admin));
    }

    private static object Daily(string time = "30 2") => new { cron = $"{time} * * *", timeZone = "Europe/Paris", catchUp = false };

    private static object Retention() => new { keepLast = 3, keepDaily = 7, keepWeekly = 4, keepMonthly = 12, keepYearly = 0, pruneMode = "eachRun" };

    private static Task<HttpResponseMessage> CreateAsync(Setup setup, object? schedule, object? retention = null, string name = "Documents") =>
        setup.Admin.PostAsync("/api/v1/jobs", new { agentId = setup.Agent.AgentId, destinationId = setup.Destination, name, sources = Docs, schedule, retention });

    private static async Task<JsonElement> JobAsync(Setup setup, object? schedule, object? retention = null, string name = "Documents")
    {
        using var response = await CreateAsync(setup, schedule, retention, name);
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await JsonOf(response)).GetProperty("job");
    }

    [Fact]
    public async Task AJob_WithoutSchedule_RunsOnDemandOnly_AndKeepsEverything()
    {
        await using var setup = await SetupAsync();

        var job = await JobAsync(setup, null);

        job.GetProperty("schedule").ValueKind.Should().Be(JsonValueKind.Null);
        job.GetProperty("nextRunAt").ValueKind.Should().Be(JsonValueKind.Null);
        var retention = job.GetProperty("retention");
        retention.GetProperty("keepLast").GetInt32().Should().Be(0);
        retention.GetProperty("keepDaily").GetInt32().Should().Be(0);
        retention.GetProperty("pruneMode").GetString().Should().Be("weekly");
    }

    [Fact]
    public async Task Create_StoresTheScheduleAndTheRetention_AndWorksOutTheNextRun()
    {
        await using var setup = await SetupAsync();

        var job = await JobAsync(setup, new { cron = " 30   2 * * * ", timeZone = "Europe/Paris" }, Retention());

        var id = job.GetProperty("id").GetGuid();
        using var read = await setup.Admin.GetAsync($"/api/v1/jobs/{id}");
        foreach (var body in new[] { job, await JsonOf(read) })
        {
            var schedule = body.GetProperty("schedule");
            schedule.GetProperty("cron").GetString().Should().Be("30 2 * * *", "spaces are normalized");
            schedule.GetProperty("timeZone").GetString().Should().Be("Europe/Paris");
            schedule.GetProperty("catchUp").GetBoolean().Should().BeTrue("catching up is the default");
            var retention = body.GetProperty("retention");
            retention.GetProperty("keepLast").GetInt32().Should().Be(3);
            retention.GetProperty("keepMonthly").GetInt32().Should().Be(12);
            retention.GetProperty("pruneMode").GetString().Should().Be("eachRun");
            var next = body.GetProperty("nextRunAt").GetDateTimeOffset();
            next.Should().BeAfter(DateTimeOffset.UtcNow).And.BeBefore(DateTimeOffset.UtcNow.AddDays(1).AddHours(1));
            TimeZoneInfo.ConvertTime(next, TimeZoneInfo.FindSystemTimeZoneById("Europe/Paris")).Minute.Should().Be(30);
        }
    }

    [Fact]
    public async Task Update_ReplacesTheSchedule_AndAnAbsentScheduleMeansOnDemand()
    {
        await using var setup = await SetupAsync();
        var id = (await JobAsync(setup, Daily())).GetProperty("id").GetGuid();

        using var changed = await setup.Admin.SendAsync(HttpMethod.Put, $"/api/v1/jobs/{id}", new { name = "Documents", enabled = true, sources = Docs, schedule = new { cron = "0 */6 * * *", timeZone = "UTC", catchUp = true } });
        changed.StatusCode.Should().Be(HttpStatusCode.OK);
        (await JsonOf(changed)).GetProperty("schedule").GetProperty("cron").GetString().Should().Be("0 */6 * * *");

        using var removed = await setup.Admin.SendAsync(HttpMethod.Put, $"/api/v1/jobs/{id}", new { name = "Documents", enabled = true, sources = Docs });
        removed.StatusCode.Should().Be(HttpStatusCode.OK);
        (await JsonOf(removed)).GetProperty("schedule").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task ADisabledJob_HasNoNextRun()
    {
        await using var setup = await SetupAsync();

        using var response = await setup.Admin.PostAsync("/api/v1/jobs", new { agentId = setup.Agent.AgentId, destinationId = setup.Destination, name = "Off", enabled = false, sources = Docs, schedule = Daily() });

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        (await JsonOf(response)).GetProperty("job").GetProperty("nextRunAt").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Theory]
    [InlineData("* * * * *", "Europe/Paris", "schedule.cron")]
    [InlineData("*/2 * * * *", "Europe/Paris", "schedule.cron")]
    [InlineData("0,3 4 * * *", "Europe/Paris", "schedule.cron")]
    [InlineData("0 0 30 2 *", "Europe/Paris", "schedule.cron")]
    [InlineData("0 2 * *", "Europe/Paris", "schedule.cron")]
    [InlineData("0 0 0 * * *", "Europe/Paris", "schedule.cron")]
    [InlineData("@daily", "Europe/Paris", "schedule.cron")]
    [InlineData("61 2 * * *", "Europe/Paris", "schedule.cron")]
    [InlineData("0 2 * * *", "Mars/Olympus", "schedule.timeZone")]
    public async Task AnInvalidSchedule_IsRefused_WithItsField(string cron, string timeZone, string field)
    {
        await using var setup = await SetupAsync();

        using var response = await CreateAsync(setup, new { cron, timeZone });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await JsonOf(response)).GetProperty("errors").TryGetProperty(field, out _).Should().BeTrue();
    }

    [Fact]
    public async Task AnInvalidRetention_IsRefused_WithEveryField()
    {
        await using var setup = await SetupAsync();

        using var response = await CreateAsync(setup, null, new { keepLast = -1, keepDaily = 10_001, pruneMode = "daily" });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var errors = (await JsonOf(response)).GetProperty("errors");
        errors.TryGetProperty("retention.keepLast", out _).Should().BeTrue();
        errors.TryGetProperty("retention.keepDaily", out _).Should().BeTrue();
        errors.TryGetProperty("retention.pruneMode", out _).Should().BeTrue();
    }

    [Fact]
    public async Task Preview_GivesTheNextFiveRuns_InTheTimeZone()
    {
        await using var setup = await SetupAsync();

        using var response = await setup.Admin.PostAsync("/api/v1/schedules/preview", new { cron = "15 3 * * 1", timeZone = "America/New_York" });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await JsonOf(response);
        body.GetProperty("cron").GetString().Should().Be("15 3 * * 1");
        var occurrences = body.GetProperty("occurrences").EnumerateArray().Select(o => o.GetDateTimeOffset()).ToList();
        occurrences.Should().HaveCount(5).And.BeInAscendingOrder();
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        occurrences.Select(o => TimeZoneInfo.ConvertTime(o, zone)).Should().AllSatisfy(local =>
        {
            local.DayOfWeek.Should().Be(DayOfWeek.Monday);
            local.Hour.Should().Be(3);
            local.Minute.Should().Be(15);
        });
    }

    [Fact]
    public async Task Preview_RefusesAnInvalidExpression_AndAnonymousCallers()
    {
        await using var setup = await SetupAsync();

        using var invalid = await setup.Admin.PostAsync("/api/v1/schedules/preview", new { cron = "*/1 * * * *", timeZone = "UTC" });
        using var empty = await setup.Admin.PostAsync("/api/v1/schedules/preview", new { cron = "", timeZone = "UTC" });
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        empty.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        using var anonymous = ApiClient.ForUrl(new Uri($"http://127.0.0.1:{setup.Factory.HttpPort}"));
        using var refused = await anonymous.PostAsync("/api/v1/schedules/preview", new { cron = "0 2 * * *" });
        refused.StatusCode.Should().BeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.BadRequest, HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Connect_SendsTheCompleteSchedule_WithoutSecret_ThenNothingWhenTheRevisionIsCurrent()
    {
        await using var setup = await SetupAsync();
        var scheduled = await JobAsync(setup, Daily(), Retention(), "Scheduled");
        var onDemand = await JobAsync(setup, null, null, "On demand");
        var other = await AgentAsync(setup.Factory, hostname: "vps-02");
        await JobAsync(setup with { Agent = other }, Daily(), null, "Another agent's");

        string revision;
        await using (var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent))
        {
            var message = await agent.NextRequestAsync(ServerMessage.PayloadOneofCase.SyncSchedule);
            await agent.AcknowledgeAsync(message);
            var schedule = message.SyncSchedule;
            revision = schedule.Revision;
            revision.Should().MatchRegex("^[0-9a-f]{32}$");
            schedule.Jobs.Select(j => j.JobId).Should().BeEquivalentTo(
                [scheduled.GetProperty("id").GetGuid().ToString(), onDemand.GetProperty("id").GetGuid().ToString()],
                "only this agent's jobs are sent");

            var definition = schedule.Jobs.Single(j => j.Name == "Scheduled");
            definition.Enabled.Should().BeTrue();
            definition.Sources.Select(s => s.Path.Path).Should().Equal("/srv/docs");
            definition.Cron.Should().Be("30 2 * * *");
            definition.Timezone.Should().Be("Europe/Paris");
            definition.CatchUp.Should().BeFalse();
            definition.DestinationId.Should().Be(setup.Destination.ToString());
            definition.Retention.KeepLast.Should().Be(3);
            definition.Retention.KeepDaily.Should().Be(7);
            definition.Retention.KeepWeekly.Should().Be(4);
            definition.Retention.KeepMonthly.Should().Be(12);
            definition.Retention.KeepYearly.Should().Be(0);
            definition.Retention.PruneMode.Should().Be(PruneMode.EachRun);
            schedule.Jobs.Single(j => j.Name == "On demand").Cron.Should().BeEmpty();

            var bytes = schedule.ToByteArray();
            foreach (var secret in new[] { ClientSecret, AccessToken, RefreshToken })
            {
                System.Text.Encoding.UTF8.GetString(bytes).Should().NotContain(secret);
            }
        }

        await using var again = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent, revision);
        await again.ShouldHaveReceivedNothingAsync("the agent already has this revision", ignoreSchedules: false);
    }

    [Fact]
    public async Task AChange_ReachesTheConnectedAgent_InLessThanFiveSeconds()
    {
        await using var setup = await SetupAsync();
        var id = (await JobAsync(setup, Daily())).GetProperty("id").GetGuid();
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);
        var first = await agent.NextRequestAsync(ServerMessage.PayloadOneofCase.SyncSchedule);
        await agent.AcknowledgeAsync(first);

        var clock = Stopwatch.StartNew();
        using var changed = await setup.Admin.SendAsync(HttpMethod.Put, $"/api/v1/jobs/{id}", new { name = "Documents", enabled = false, sources = Docs, schedule = Daily("0 4") });
        changed.StatusCode.Should().Be(HttpStatusCode.OK);
        var update = await agent.NextRequestAsync(ServerMessage.PayloadOneofCase.SyncSchedule);
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
        await agent.AcknowledgeAsync(update);

        update.SyncSchedule.Revision.Should().NotBe(first.SyncSchedule.Revision);
        var job = update.SyncSchedule.Jobs.Single();
        job.Cron.Should().Be("0 4 * * *");
        job.Enabled.Should().BeFalse("a disabled job is sent too: the agent must stop running it");

        using var deleted = await setup.Admin.SendAsync(HttpMethod.Delete, $"/api/v1/jobs/{id}");
        deleted.StatusCode.Should().Be(HttpStatusCode.NoContent);
        var empty = await agent.NextRequestAsync(ServerMessage.PayloadOneofCase.SyncSchedule);
        await agent.AcknowledgeAsync(empty);
        empty.SyncSchedule.Jobs.Should().BeEmpty();
        empty.SyncSchedule.Revision.Should().NotBe(update.SyncSchedule.Revision);
    }

    [Fact]
    public async Task AnotherTenantsAgent_NeverReceivesTheseJobs()
    {
        await using var setup = await SetupAsync();
        var tenant = await TestTenants.CreateAsync(setup.Factory, "Other");
        var foreign = await AgentAsync(setup.Factory, tenantId: tenant, hostname: "foreign");
        await JobAsync(setup, Daily());

        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, foreign);
        var message = await agent.NextRequestAsync(ServerMessage.PayloadOneofCase.SyncSchedule);
        await agent.AcknowledgeAsync(message);

        message.SyncSchedule.Jobs.Should().BeEmpty();
    }
}
