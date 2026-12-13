using System.Net;
using System.Text.Json;
using BackupHub.Contracts.V1;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Jobs;
using BackupHub.Domain.Notifications;
using BackupHub.Domain.Security;
using BackupHub.Infrastructure.Alerts;
using BackupHub.Infrastructure.Notifications;
using BackupHub.Infrastructure.Persistence;
using BackupHub.Server.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static BackupHub.Server.IntegrationTests.Infrastructure.JobTestKit;
using ProtoSummary = BackupHub.Contracts.V1.RunSummary;
using ProtoTrigger = BackupHub.Contracts.V1.RunTrigger;

namespace BackupHub.Server.IntegrationTests;

/// <summary>
/// Phase 08, sub-step 08b-2: the detection of anomalies (F35) at the end of each successful backup, and the weekly report
/// (F33) at the day and hour of the tenant's settings, both sent through the rules of the notification engine.
/// </summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class ReportAndAnomalyTests(PostgresFixture postgres)
{
    private const long MiB = 1024 * 1024;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record Setup(ServerFactory Factory, ApiClient Admin, EnrolledTestAgent Agent, Guid DestinationId, FakeHttpReceiver Receiver) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Admin.Dispose();
            Agent.Dispose();
            await Factory.DisposeAsync();
            await Receiver.DisposeAsync();
        }

        public Task<int> DispatchAsync() =>
            Factory.Services.GetRequiredService<NotificationDispatcher>().DispatchAsync(DateTimeOffset.UtcNow.AddDays(30), Ct);

        public Task<int> SweepAsync(DateTimeOffset at) =>
            Factory.Services.GetRequiredService<NotificationSweeper>().SweepAsync(at, Ct);
    }

    private async Task<Setup> SetupAsync()
    {
        var receiver = await FakeHttpReceiver.StartAsync();
        var factory = await StartAsync(postgres, new Dictionary<string, string?>
        {
            ["BackupHub:PublicUrl"] = "https://backups.example.test",
            ["BackupHub:Alerts:DispatchInterval"] = "00:30:00",
            ["BackupHub:Alerts:LateCheckInterval"] = "01:00:00",
            ["BackupHub:Notifications:SweepInterval"] = "01:00:00",
        });
        var (admin, _) = await SignedInAsync(factory);
        var agent = await AgentAsync(factory);
        var destination = await DestinationAsync(admin);
        return new Setup(factory, admin, agent, destination, receiver);
    }

    private static async Task<Guid> ChannelAsync(Setup setup, string type, string path)
    {
        using var response = await setup.Admin.PostAsync("/api/v1/notifications/channels", new { type, name = type + path, url = setup.Receiver.Url(path) });
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await JsonOf(response)).GetProperty("id").GetGuid();
    }

    private static async Task<HttpResponseMessage> RuleAsync(Setup setup, Guid channelId, string notificationEvent, object? filter = null) =>
        await setup.Admin.PostAsync("/api/v1/notifications/rules", new { name = notificationEvent, @event = notificationEvent, channelId, filter, cooldownMinutes = 0 });

    private static async Task<Guid> JobAsync(Setup setup, string name)
    {
        using var response = await setup.Admin.PostAsync("/api/v1/jobs", new { agentId = setup.Agent.AgentId, destinationId = setup.DestinationId, name, sources = Paths("/srv/" + name) });
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await JsonOf(response)).GetProperty("job").GetProperty("id").GetGuid();
    }

    private static JobEvent Succeeded(Guid jobId, DateTimeOffset at, long added, long durationMs = 240_000) => new()
    {
        RunId = Guid.CreateVersion7().ToString(),
        JobId = jobId.ToString(),
        Type = JobEventType.Succeeded,
        Trigger = ProtoTrigger.Scheduled,
        TimestampUnixMs = at.ToUnixTimeMilliseconds(),
        Summary = new ProtoSummary { SnapshotId = new string('d', 64), FilesNew = 1, DataAddedBytes = added, TotalFilesProcessed = 2, TotalBytesProcessed = 20, DurationMs = durationMs },
    };

    private static JobEvent Failed(Guid jobId, DateTimeOffset at) => new()
    {
        RunId = Guid.CreateVersion7().ToString(),
        JobId = jobId.ToString(),
        Type = JobEventType.Failed,
        Trigger = ProtoTrigger.Scheduled,
        TimestampUnixMs = at.ToUnixTimeMilliseconds(),
        ErrorMessage = "boom",
    };

    /// <summary>Waits until the server stored <paramref name="count"/> ended runs (each run is compared with the ones before it).</summary>
    private static async Task WaitRunsAsync(Setup setup, int count)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            await using (var scope = TestTenants.Scope(setup.Factory))
            {
                var db = scope.ServiceProvider.GetRequiredService<BackupHubDbContext>();
                if (await db.JobRuns.CountAsync(r => r.Status == RunStatus.Succeeded || r.Status == RunStatus.Failed, Ct) >= count)
                {
                    return;
                }
            }

            DateTime.UtcNow.Should().BeBefore(deadline, $"{count} runs should be stored within 10 s");
            await Task.Delay(50, Ct);
        }
    }

    private static async Task<List<JsonElement>> DeliveriesAsync(Setup setup)
    {
        using var response = await setup.Admin.GetAsync("/api/v1/notifications/deliveries");
        return [.. (await JsonOf(response)).EnumerateArray()];
    }

    private static async Task<List<JsonElement>> AnomaliesAsync(ApiClient client, Guid? jobId = null)
    {
        using var response = await client.GetAsync("/api/v1/anomalies" + (jobId is { } id ? $"?jobId={id}" : string.Empty));
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return [.. (await JsonOf(response)).EnumerateArray()];
    }

    [Fact]
    public async Task AVolumeFifteenTimesTheUsual_IsAnAnomaly_KeptAndNotified_AfterAStableHistoryWithout()
    {
        await using var setup = await SetupAsync();
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);
        var jobId = await JobAsync(setup, "Documents");
        using (var rule = await RuleAsync(setup, await ChannelAsync(setup, "discord", "/discord"), "anomaly"))
        {
            rule.StatusCode.Should().Be(HttpStatusCode.Created);
        }

        var start = DateTimeOffset.UtcNow.AddDays(-2);
        long[] stable = [94, 97, 100, 103, 106, 100, 98];
        for (var i = 0; i < stable.Length; i++)
        {
            await agent.SendAsync(new AgentMessage { JobEvent = Succeeded(jobId, start.AddHours(i), stable[i] * MiB) });
            // Each run is judged against the ones stored before it.
            await WaitRunsAsync(setup, i + 1);
        }

        await Task.Delay(300, Ct);
        (await AnomaliesAsync(setup.Admin)).Should().BeEmpty("a stable history gives no false positive");

        await agent.SendAsync(new AgentMessage { JobEvent = Succeeded(jobId, start.AddHours(10), 1500 * MiB) });
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!(await DeliveriesAsync(setup)).Any(d => d.GetProperty("event").GetString() == "anomaly"))
        {
            DateTime.UtcNow.Should().BeBefore(deadline);
            await Task.Delay(50, Ct);
        }

        var anomaly = (await AnomaliesAsync(setup.Admin, jobId)).Should().ContainSingle().Subject;
        anomaly.GetProperty("metric").GetString().Should().Be("dataAdded");
        anomaly.GetProperty("ratio").GetDouble().Should().Be(15);
        anomaly.GetProperty("usual").GetInt64().Should().Be(100 * MiB);
        anomaly.GetProperty("jobName").GetString().Should().Be("Documents");

        (await setup.DispatchAsync()).Should().Be(1);
        var content = setup.Receiver.Requests.Single(r => r.Path == "/discord").Json.GetProperty("content").GetString();
        content.Should().StartWith("Sauvegarde inhabituelle\n")
            .And.Contain("volume ajouté 15 fois supérieur à l'habitude")
            .And.Contain("chiffrement massif de fichiers")
            .And.Contain("https://backups.example.test/jobs/" + jobId);

        // A viewer reads the anomalies, as the runs.
        var (viewer, _) = await SignedInAsync(setup.Factory, Roles.Viewer);
        using (viewer)
        {
            (await AnomaliesAsync(viewer)).Should().ContainSingle();
        }

        // Another tenant sees none of them.
        var other = await TestTenants.CreateAsync(setup.Factory, "Other");
        await using var scope = TestTenants.Scope(setup.Factory, other);
        (await scope.ServiceProvider.GetRequiredService<BackupHubDbContext>().JobAnomalies.CountAsync(Ct)).Should().Be(0);
    }

    [Fact]
    public async Task TheWeeklyReport_IsExact_OnATestDataSet()
    {
        await using var setup = await SetupAsync();
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);
        var documents = await JobAsync(setup, "Documents");
        var mails = await JobAsync(setup, "Mails");
        var end = DateTimeOffset.UtcNow.AddMinutes(1);
        var start = end.AddDays(-7);

        JobEvent[] events =
        [
            // Before the period: not counted, but the last success of Mails.
            Succeeded(mails, start.AddHours(-1), 999 * MiB),
            Succeeded(documents, start.AddDays(1), 10 * MiB),
            Succeeded(documents, start.AddDays(2), 20 * MiB),
            Failed(documents, start.AddDays(3)),
            Succeeded(documents, start.AddDays(4), 30 * MiB),
            Failed(mails, start.AddDays(5)),
            Failed(mails, start.AddDays(6)),
        ];
        foreach (var jobEvent in events)
        {
            await agent.SendAsync(new AgentMessage { JobEvent = jobEvent });
        }

        await WaitRunsAsync(setup, events.Length);
        await using var scope = TestTenants.Scope(setup.Factory);
        var db = scope.ServiceProvider.GetRequiredService<BackupHubDbContext>();
        var lastRun = await db.JobRuns.AsNoTracking().Where(r => r.JobId == documents).OrderByDescending(r => r.FinishedAt).FirstAsync(Ct);
        db.JobAnomalies.Add(JobAnomaly.Create(Guid.CreateVersion7(), documents, lastRun.Id, setup.Agent.AgentId, new AnomalyFinding(AnomalyMetric.Duration, 3_600_000, 240_000, 15), start.AddDays(4)));
        // Outside the period: not in the report.
        db.JobAnomalies.Add(JobAnomaly.Create(Guid.CreateVersion7(), documents, Guid.CreateVersion7(), setup.Agent.AgentId, new AnomalyFinding(AnomalyMetric.DataAdded, 1, 1, 1), start.AddDays(-1)));
        var repositoryId = await db.Repositories.Where(r => r.DestinationId == setup.DestinationId).Select(r => r.Id).FirstAsync(Ct);
        db.RepositoryStats.Add(RepositoryStats.TryCreate(Guid.CreateVersion7(), repositoryId, start.AddDays(6), 5 * 1024 * MiB, 6 * 1024 * MiB, 9, 100 * 1024 * MiB, 95 * 1024 * MiB, 5 * 1024 * MiB, 0)!);
        await db.SaveChangesAsync(Ct);

        var report = await scope.ServiceProvider.GetRequiredService<WeeklyReports>().BuildAsync(start, end, Ct);

        report.Totals.Should().Be(new ReportTotals(Agents: 1, Jobs: 2, RunsSucceeded: 3, RunsFailed: 3, DataAddedBytes: 60 * MiB, Anomalies: 1));
        report.Agents.Should().ContainSingle().Which.Should().Match<ReportAgent>(a => a.Name == "vps-01" && a.Jobs == 2 && a.RunsSucceeded == 3 && a.RunsFailed == 3);
        report.Jobs.Select(j => (j.Name, j.RunsSucceeded, j.RunsFailed, j.DataAddedBytes)).Should().Equal(("Documents", 3, 1, 60 * MiB), ("Mails", 0, 2, 0L));
        report.Jobs.Single(j => j.Name == "Mails").LastSuccessAt.Should().BeCloseTo(start.AddHours(-1), TimeSpan.FromMilliseconds(1));
        report.Destinations.Should().ContainSingle().Which.Should().Match<ReportDestination>(d => d.StoredBytes == 5 * 1024 * MiB && d.UsedPercent == 95);
        report.Anomalies.Should().ContainSingle().Which.Metric.Should().Be(AnomalyMetric.Duration);
        report.Actions.Should().Equal(
            new ReportAction(ReportActionKind.JobFailing, "Mails"),
            new ReportAction(ReportActionKind.QuotaNearlyFull, (await db.Destinations.AsNoTracking().SingleAsync(Ct)).Name),
            new ReportAction(ReportActionKind.CheckAnomaly, "Documents"));
    }

    [Fact]
    public async Task TheWeeklyReport_GoesAtItsTime_Once_ThroughItsRules()
    {
        await using var setup = await SetupAsync();
        await JobAsync(setup, "Documents");
        var slot = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(3).AddHours(6), TimeSpan.Zero);
        using (var saved = await setup.Admin.SendAsync(HttpMethod.Put, "/api/v1/notifications/settings", new
        {
            reportDay = NotificationSettings.DayName(slot.DayOfWeek),
            reportHour = 6,
            reportTimeZone = "UTC",
            anomalyFactor = 6,
        }))
        {
            saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync(Ct));
            var settings = await JsonOf(saved);
            settings.GetProperty("nextReportAt").GetDateTimeOffset().Should().Be(slot);
            settings.GetProperty("anomalyFactor").GetInt32().Should().Be(6);
        }

        using (var rule = await RuleAsync(setup, await ChannelAsync(setup, "webhook", "/hook"), "weeklyReport"))
        {
            rule.StatusCode.Should().Be(HttpStatusCode.Created);
        }

        (await setup.SweepAsync(slot.AddMinutes(-1))).Should().Be(0);
        (await setup.SweepAsync(slot.AddMinutes(1))).Should().Be(1);
        (await setup.SweepAsync(slot.AddMinutes(30))).Should().Be(0, "a report time gives one report");

        (await setup.DispatchAsync()).Should().Be(1);
        var body = setup.Receiver.Requests.Single(r => r.Path == "/hook").Json;
        body.GetProperty("event").GetString().Should().Be("weeklyReport");
        body.GetProperty("title").GetString().Should().Be("Rapport hebdomadaire");
        var report = body.GetProperty("items")[0].GetProperty("report");
        report.GetProperty("periodEnd").GetDateTimeOffset().Should().Be(slot);
        report.GetProperty("periodStart").GetDateTimeOffset().Should().Be(slot.AddDays(-7));
        report.GetProperty("totals").GetProperty("jobs").GetInt32().Should().Be(1);
        report.GetProperty("actions")[0].GetProperty("kind").GetString().Should().Be("agentOffline");
    }

    [Fact]
    public async Task TheReport_CanBeAskedNow_OnlyWithARule_AndTheSettings_AreChecked_AndAudited()
    {
        await using var setup = await SetupAsync();

        using (var defaults = await setup.Admin.GetAsync("/api/v1/notifications/settings"))
        {
            var body = await JsonOf(defaults);
            body.GetProperty("reportDay").GetString().Should().Be("monday");
            body.GetProperty("reportHour").GetInt32().Should().Be(8);
            body.GetProperty("reportTimeZone").GetString().Should().Be("Europe/Paris");
            body.GetProperty("anomalyFactor").GetInt32().Should().Be(5);
        }

        using (var invalid = await setup.Admin.SendAsync(HttpMethod.Put, "/api/v1/notifications/settings", new { reportDay = "lundi", reportHour = 25, reportTimeZone = "Nowhere/City", anomalyFactor = 50 }))
        {
            invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await JsonOf(invalid)).GetProperty("errors").EnumerateObject().Select(e => e.Name).Should().BeEquivalentTo("reportDay", "reportHour", "reportTimeZone", "anomalyFactor");
        }

        using (var none = await setup.Admin.PostAsync("/api/v1/notifications/report/send"))
        {
            none.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await JsonOf(none)).GetProperty("code").GetString().Should().Be("no_report_rule");
        }

        var hook = await ChannelAsync(setup, "webhook", "/hook");
        using (var filtered = await RuleAsync(setup, hook, "weeklyReport", new { jobIds = new[] { Guid.NewGuid() } }))
        {
            filtered.StatusCode.Should().Be(HttpStatusCode.BadRequest, "the report covers the whole tenant");
        }

        using (var rule = await RuleAsync(setup, hook, "weeklyReport"))
        {
            rule.StatusCode.Should().Be(HttpStatusCode.Created);
        }

        using (var sent = await setup.Admin.PostAsync("/api/v1/notifications/report/send"))
        {
            sent.StatusCode.Should().Be(HttpStatusCode.OK);
            (await JsonOf(sent)).GetProperty("queued").GetInt32().Should().Be(1);
        }

        using (var saved = await setup.Admin.SendAsync(HttpMethod.Put, "/api/v1/notifications/settings", new { reportDay = "friday", reportHour = 18 }))
        {
            saved.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        await using var scope = TestTenants.Scope(setup.Factory);
        var actions = await scope.ServiceProvider.GetRequiredService<BackupHubDbContext>().AuditEntries.AsNoTracking().Select(e => e.Action).ToListAsync(Ct);
        actions.Should().Contain([AuditAction.WeeklyReportRequested, AuditAction.NotificationSettingsUpdated]);

        var (viewer, _) = await SignedInAsync(setup.Factory, Roles.Viewer);
        using (viewer)
        {
            using var read = await viewer.GetAsync("/api/v1/notifications/settings");
            read.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            using var send = await viewer.PostAsync("/api/v1/notifications/report/send");
            send.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
    }

    [Theory]
    [InlineData("anomaly", "fr", "Sauvegarde inhabituelle", "14 fois supérieur")]
    [InlineData("weeklyReport", "fr", "Rapport hebdomadaire", "Libérer de l'espace sur « Google Drive »")]
    [InlineData("weeklyReport", "en", "Weekly report", "Agent nas")]
    public async Task TheDefaultTemplates_OfTheNewEvents_RenderTheirSample(string notificationEvent, string locale, string title, string excerpt)
    {
        await using var setup = await SetupAsync();

        using var preview = await setup.Admin.PostAsync("/api/v1/notifications/templates/preview", new { @event = notificationEvent, locale, kind = "email", subject = "{{ subject }}", html = "{{ title }}|{{ intro }}{% for row in rows %}|{{ row.label }}: {{ row.value }}{% endfor %}", text = "{{ intro }}" });

        preview.StatusCode.Should().Be(HttpStatusCode.OK, await preview.Content.ReadAsStringAsync(Ct));
        var html = WebUtility.HtmlDecode((await JsonOf(preview)).GetProperty("html").GetString()!);
        html.Should().StartWith(title).And.Contain(excerpt);
    }
}
