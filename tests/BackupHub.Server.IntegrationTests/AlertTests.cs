using System.Net;
using BackupHub.Application.Alerts;
using BackupHub.Contracts.V1;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Security;
using BackupHub.Infrastructure.Alerts;
using BackupHub.Infrastructure.Persistence;
using BackupHub.Server.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static BackupHub.Server.IntegrationTests.Infrastructure.JobTestKit;
using ProtoSummary = BackupHub.Contracts.V1.RunSummary;
using ProtoTrigger = BackupHub.Contracts.V1.RunTrigger;

namespace BackupHub.Server.IntegrationTests;

/// <summary>
/// Phase 05, sub-step 05c: e-mail alerts per job (F36). A fake SMTP server receives the mails: one for a failure, one
/// for a success when the box is ticked, none when it is not, one late alert per lateness (even with the agent off),
/// then one recovery at the next success. The queue retries, and shows what it gave up.
/// </summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class AlertTests(PostgresFixture postgres)
{
    private static readonly string SnapshotId = new('d', 64);
    private static readonly string[] Recipients = ["ops@example.test", "boss@example.test"];
    private static readonly object[] DocsSource = Paths("/srv/docs");
    private static readonly string[] DuplicateRecipients = ["A@Example.test", "a@example.test"];
    private static readonly string[] BadRecipients = ["nope", "x@y.test"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record Setup(ServerFactory Factory, ApiClient Admin, EnrolledTestAgent Agent, Guid DestinationId, FakeSmtpServer Smtp) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Admin.Dispose();
            Agent.Dispose();
            await Factory.DisposeAsync();
            await Smtp.DisposeAsync();
        }

        public Task<int> DispatchAsync(DateTimeOffset? at = null) =>
            Factory.Services.GetRequiredService<NotificationDispatcher>().DispatchAsync(at ?? DateTimeOffset.UtcNow, Ct);

        public Task<int> SweepLateAsync(DateTimeOffset at) =>
            Factory.Services.GetRequiredService<LateJobSweeper>().SweepAsync(at, Ct);
    }

    private async Task<Setup> SetupAsync(bool smtpConfigured = true)
    {
        var smtp = new FakeSmtpServer();
        var factory = await StartAsync(postgres, new Dictionary<string, string?>
        {
            ["BackupHub:PublicUrl"] = "https://backups.example.test",
            // The tests drive the dispatcher and the sweeper themselves.
            ["BackupHub:Alerts:DispatchInterval"] = "00:30:00",
            ["BackupHub:Alerts:LateCheckInterval"] = "01:00:00",
            ["BackupHub:Alerts:RetryDelays:0"] = "00:00:01",
            ["BackupHub:Alerts:RetryDelays:1"] = "00:00:02",
        });
        var (admin, _) = await SignedInAsync(factory);
        var agent = await AgentAsync(factory);
        var destination = await DestinationAsync(admin);
        if (smtpConfigured)
        {
            using var saved = await admin.SendAsync(HttpMethod.Put, "/api/v1/admin/email", new
            {
                host = "127.0.0.1",
                port = smtp.Port,
                security = "none",
                fromAddress = "backups@example.test",
                fromName = "Backups",
            });
            saved.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        return new Setup(factory, admin, agent, destination, smtp);
    }

    private static async Task<Guid> CreateJobAsync(Setup setup, string name, object? alerts, object? schedule = null)
    {
        using var response = await setup.Admin.PostAsync("/api/v1/jobs", new
        {
            agentId = setup.Agent.AgentId,
            destinationId = setup.DestinationId,
            name,
            sources = DocsSource,
            alerts,
            schedule,
        });
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await JsonOf(response)).GetProperty("job").GetProperty("id").GetGuid();
    }

    private static object Alerts(bool onFailure = true, bool onSuccess = false, bool onLate = true, string[]? recipients = null) =>
        new { onFailure, onSuccess, onLate, recipients = recipients ?? Recipients };

    private static JobEvent Failed(Guid jobId, string message, Guid? runId = null) => new()
    {
        RunId = (runId ?? Guid.CreateVersion7()).ToString(),
        JobId = jobId.ToString(),
        Type = JobEventType.Failed,
        Trigger = ProtoTrigger.Scheduled,
        TimestampUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        ErrorMessage = message,
    };

    private static JobEvent Succeeded(Guid jobId)
    {
        var done = new JobEvent
        {
            RunId = Guid.CreateVersion7().ToString(),
            JobId = jobId.ToString(),
            Type = JobEventType.Succeeded,
            Trigger = ProtoTrigger.Scheduled,
            TimestampUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
        done.Summary = new ProtoSummary
        {
            SnapshotId = SnapshotId,
            FilesNew = 4,
            DataAddedBytes = 2048,
            TotalFilesProcessed = 25,
            TotalBytesProcessed = 3L * 1024 * 1024 * 1024,
            DurationMs = 65_000,
        };
        return done;
    }

    private static async Task<List<MailMessageDto>> OutboxAsync(Setup setup)
    {
        using var response = await setup.Admin.GetAsync("/api/v1/admin/email/outbox");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await JsonOf(response)).EnumerateArray()
            .Select(e => new MailMessageDto(
                e.GetProperty("id").GetGuid(),
                e.GetProperty("kind").GetString()!,
                e.GetProperty("status").GetString()!,
                [.. e.GetProperty("recipients").EnumerateArray().Select(r => r.GetString()!)],
                e.GetProperty("jobName").GetString(),
                e.GetProperty("attempts").GetInt32(),
                e.GetProperty("lastError").GetString(),
                e.GetProperty("createdAt").GetDateTimeOffset(),
                null,
                e.GetProperty("nextAttemptAt").GetDateTimeOffset()))
            .ToList();
    }

    private static async Task QueuedAsync(Setup setup, int count)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while ((await OutboxAsync(setup)).Count < count)
        {
            DateTime.UtcNow.Should().BeBefore(deadline, $"{count} mail(s) should be queued within 10 s");
            await Task.Delay(50, Ct);
        }
    }

    [Fact]
    public async Task AFailure_SendsOneMail_ToEveryRecipient_WithTheErrorAndALink()
    {
        await using var setup = await SetupAsync();
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);
        var jobId = await CreateJobAsync(setup, "Documents", Alerts());
        var runId = Guid.CreateVersion7();

        await agent.SendAsync(new AgentMessage { JobEvent = Failed(jobId, "Source /srv/docs is missing <script>alert(1)</script>", runId) });
        await QueuedAsync(setup, 1);
        (await setup.DispatchAsync()).Should().Be(1);

        var mail = setup.Smtp.Mails.Should().ContainSingle().Subject;
        mail.From.Should().Be("backups@example.test");
        mail.To.Should().BeEquivalentTo(Recipients);
        var message = mail.Parse();
        message.Subject.Should().Contain("BackupHub").And.Contain("Documents");
        // The error is in the mail, escaped in the HTML part and as is in the plain part.
        message.HtmlBody.Should().Contain("&lt;script&gt;alert(1)&lt;/script&gt;").And.NotContain("<script>");
        message.TextBody.Should().Contain("Source /srv/docs is missing <script>alert(1)</script>");
        message.HtmlBody.Should().Contain($"https://backups.example.test/runs?job={jobId:D}&amp;run={runId:D}");
        message.TextBody.Should().Contain("vps-01").And.Contain($"https://backups.example.test/runs?job={jobId:D}&run={runId:D}");
        (await OutboxAsync(setup)).Single().Status.Should().Be("sent");
    }

    [Fact]
    public async Task ASuccess_SendsAMail_OnlyWhenTheBoxIsTicked()
    {
        await using var setup = await SetupAsync();
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);
        var quiet = await CreateJobAsync(setup, "Quiet", Alerts(onSuccess: false));
        var loud = await CreateJobAsync(setup, "Loud", Alerts(onSuccess: true));

        // Events of one stream are handled in order: once Loud's mail is queued, Quiet's success was seen too.
        await agent.SendAsync(new AgentMessage { JobEvent = Succeeded(quiet) });
        await agent.SendAsync(new AgentMessage { JobEvent = Succeeded(loud) });
        await QueuedAsync(setup, 1);
        await setup.DispatchAsync();

        var mail = setup.Smtp.Mails.Should().ContainSingle().Subject;
        var message = mail.Parse();
        message.Subject.Should().Contain("Loud");
        message.TextBody.Should().Contain("3 GiB").And.Contain("2 KiB");
        (await OutboxAsync(setup)).Should().ContainSingle();
    }

    [Fact]
    public async Task AFailure_SendsNothing_WhenTheBoxIsNotTicked_OrNobodyIsListed()
    {
        await using var setup = await SetupAsync();
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);
        var off = await CreateJobAsync(setup, "NoAlertOnFailure", Alerts(onFailure: false));
        var nobody = await CreateJobAsync(setup, "Nobody", Alerts(recipients: []));
        var watched = await CreateJobAsync(setup, "Watched", Alerts());

        await agent.SendAsync(new AgentMessage { JobEvent = Failed(off, "boom") });
        await agent.SendAsync(new AgentMessage { JobEvent = Failed(nobody, "boom") });
        await agent.SendAsync(new AgentMessage { JobEvent = Failed(watched, "boom") });
        await QueuedAsync(setup, 1);
        await setup.DispatchAsync();

        setup.Smtp.Mails.Should().ContainSingle().Which.Parse().Subject.Should().Contain("Watched");
        (await OutboxAsync(setup)).Should().ContainSingle();
    }

    [Fact]
    public async Task AReplayedEvent_QueuesOneMail()
    {
        await using var setup = await SetupAsync();
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);
        var jobId = await CreateJobAsync(setup, "Documents", Alerts());
        var failed = Failed(jobId, "boom");
        var other = await CreateJobAsync(setup, "Other", Alerts());

        await agent.SendAsync(new AgentMessage { JobEvent = failed });
        await agent.SendAsync(new AgentMessage { JobEvent = failed });
        await agent.SendAsync(new AgentMessage { JobEvent = Failed(other, "boom") });
        await QueuedAsync(setup, 2);
        await setup.DispatchAsync();

        setup.Smtp.Mails.Should().HaveCount(2);
        (await OutboxAsync(setup)).Should().HaveCount(2);
    }

    [Fact]
    public async Task AJobWhoseAgentIsOff_IsReportedLateOnce_ThenRecoveredAtItsNextSuccess()
    {
        await using var setup = await SetupAsync();
        // The agent never connects: only the server's own records say the job is late.
        var jobId = await CreateJobAsync(setup, "Nightly", Alerts(), new { cron = "*/5 * * * *", timeZone = "Europe/Paris" });
        var now = DateTimeOffset.UtcNow;

        // Period 5 min, two periods tolerated: not late at 9 minutes, late at 11.
        (await setup.SweepLateAsync(now.AddMinutes(9))).Should().Be(0);
        (await setup.SweepLateAsync(now.AddMinutes(11))).Should().Be(1);
        (await setup.SweepLateAsync(now.AddMinutes(12))).Should().Be(0);
        (await setup.SweepLateAsync(now.AddHours(3))).Should().Be(0);
        (await setup.DispatchAsync(now.AddHours(4))).Should().Be(1);

        var late = setup.Smtp.Mails.Should().ContainSingle().Subject.Parse();
        late.Subject.Should().Contain("Nightly").And.Contain("retard");
        late.TextBody.Should().Contain("Nightly");

        // The agent comes back: its next success ends the lateness with one recovery mail.
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);
        await agent.SendAsync(new AgentMessage { JobEvent = Succeeded(jobId) });
        await QueuedAsync(setup, 2);
        await setup.DispatchAsync();
        setup.Smtp.Mails.Should().HaveCount(2);
        setup.Smtp.Mails[1].Parse().Subject.Should().Contain("Nightly").And.Contain("rétablie");

        // Another success is not worth a mail (the success box is not ticked), and the job is not late any more.
        await agent.SendAsync(new AgentMessage { JobEvent = Succeeded(jobId) });
        var sentinel = await CreateJobAsync(setup, "Sentinel", Alerts());
        await agent.SendAsync(new AgentMessage { JobEvent = Failed(sentinel, "boom") });
        await QueuedAsync(setup, 3);
        await setup.DispatchAsync();
        setup.Smtp.Mails.Should().HaveCount(3);
        setup.Smtp.Mails[2].Parse().Subject.Should().Contain("Sentinel");
        (await setup.SweepLateAsync(now.AddMinutes(5))).Should().Be(0);
    }

    [Fact]
    public async Task ALateJob_IsNotReported_WhenItIsDisabled_NotScheduled_OrAskedNotTo()
    {
        await using var setup = await SetupAsync();
        await CreateJobAsync(setup, "OnDemand", Alerts());
        await CreateJobAsync(setup, "Silent", Alerts(onLate: false), new { cron = "*/5 * * * *", timeZone = "Europe/Paris" });
        await CreateJobAsync(setup, "Nobody", Alerts(recipients: []), new { cron = "*/5 * * * *", timeZone = "Europe/Paris" });

        (await setup.SweepLateAsync(DateTimeOffset.UtcNow.AddDays(2))).Should().Be(0);
    }

    [Fact]
    public async Task ATransientRefusal_IsTriedAgain_AfterTheDelay()
    {
        await using var setup = await SetupAsync();
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);
        var jobId = await CreateJobAsync(setup, "Documents", Alerts());
        setup.Smtp.Refuse(1, 451);

        await agent.SendAsync(new AgentMessage { JobEvent = Failed(jobId, "boom") });
        await QueuedAsync(setup, 1);
        var now = DateTimeOffset.UtcNow;
        (await setup.DispatchAsync(now)).Should().Be(0);
        var waiting = (await OutboxAsync(setup)).Single();
        waiting.Status.Should().Be("pending");
        waiting.Attempts.Should().Be(1);
        waiting.LastError.Should().Contain("451");

        // Not due yet: nothing is tried; due: it goes.
        (await setup.DispatchAsync(now)).Should().Be(0);
        setup.Smtp.Mails.Should().BeEmpty();
        (await setup.DispatchAsync(now.AddSeconds(5))).Should().Be(1);
        setup.Smtp.Mails.Should().ContainSingle();
        (await OutboxAsync(setup)).Single().Status.Should().Be("sent");
    }

    [Fact]
    public async Task APermanentRefusal_GivesTheMailUp_AndShowsWhy()
    {
        await using var setup = await SetupAsync();
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);
        var jobId = await CreateJobAsync(setup, "Documents", Alerts());
        setup.Smtp.Refuse(1, 550);

        await agent.SendAsync(new AgentMessage { JobEvent = Failed(jobId, "boom") });
        await QueuedAsync(setup, 1);
        await setup.DispatchAsync();

        var failed = (await OutboxAsync(setup)).Single();
        failed.Status.Should().Be("failed");
        failed.LastError.Should().Contain("550");
        (await setup.DispatchAsync(DateTimeOffset.UtcNow.AddHours(1))).Should().Be(0);
        setup.Smtp.Mails.Should().BeEmpty();
    }

    [Fact]
    public async Task WithoutAnSmtpServer_TheMailIsGivenUp_AndShowsWhy()
    {
        await using var setup = await SetupAsync(smtpConfigured: false);
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);
        var jobId = await CreateJobAsync(setup, "Documents", Alerts());

        await agent.SendAsync(new AgentMessage { JobEvent = Failed(jobId, "boom") });
        await QueuedAsync(setup, 1);
        await setup.DispatchAsync();

        var failed = (await OutboxAsync(setup)).Single();
        failed.Status.Should().Be("failed");
        failed.LastError.Should().Be("smtp_not_configured");
    }

    [Fact]
    public async Task TheSettings_NeverReturnThePassword_AndAreAuditedWithoutIt()
    {
        await using var setup = await SetupAsync(smtpConfigured: false);
        using var saved = await setup.Admin.SendAsync(HttpMethod.Put, "/api/v1/admin/email", new
        {
            host = "smtp.example.test",
            port = 587,
            security = "startTls",
            username = "robot",
            password = "s3cret-smtp-password",
            fromAddress = "backups@example.test",
        });
        saved.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await saved.Content.ReadAsStringAsync(Ct);
        body.Should().NotContain("s3cret").And.Contain("\"hasPassword\":true");

        using var read = await setup.Admin.GetAsync("/api/v1/admin/email");
        (await read.Content.ReadAsStringAsync(Ct)).Should().NotContain("s3cret");

        // Encrypted at rest.
        await using (var scope = TestTenants.Scope(setup.Factory))
        {
            var stored = await scope.ServiceProvider.GetRequiredService<BackupHubDbContext>().EmailSettings.AsNoTracking().SingleAsync(Ct);
            stored.PasswordProtected.Should().NotBeNullOrEmpty().And.NotContain("s3cret");
        }

        // A save without password keeps it; asking to clear it removes it.
        using var kept = await setup.Admin.SendAsync(HttpMethod.Put, "/api/v1/admin/email", new { host = "smtp.example.test", port = 587, security = "startTls", username = "robot", fromAddress = "backups@example.test" });
        (await JsonOf(kept)).GetProperty("hasPassword").GetBoolean().Should().BeTrue();
        using var cleared = await setup.Admin.SendAsync(HttpMethod.Put, "/api/v1/admin/email", new { host = "smtp.example.test", port = 587, security = "startTls", username = "robot", clearPassword = true, fromAddress = "backups@example.test" });
        (await JsonOf(cleared)).GetProperty("hasPassword").GetBoolean().Should().BeFalse();

        var audit = await AuditAsync(setup.Factory, AuditAction.EmailSettingsUpdated);
        audit.Should().HaveCount(3);
        audit.Should().OnlyContain(e => e.Details == null || !e.Details.Contains("s3cret", StringComparison.Ordinal));
        audit[0].Details.Should().Contain("\"passwordChanged\": \"true\"");
    }

    [Fact]
    public async Task TheSettings_AreRefused_WhenInvalid_OrNotAnAdministrator()
    {
        await using var setup = await SetupAsync(smtpConfigured: false);
        using var invalid = await setup.Admin.SendAsync(HttpMethod.Put, "/api/v1/admin/email", new { host = "", port = 70000, security = "tls", fromAddress = "nope" });
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var errors = (await JsonOf(invalid)).GetProperty("errors");
        errors.TryGetProperty("host", out _).Should().BeTrue();
        errors.TryGetProperty("port", out _).Should().BeTrue();
        errors.TryGetProperty("security", out _).Should().BeTrue();
        errors.TryGetProperty("fromAddress", out _).Should().BeTrue();

        var (viewer, _) = await SignedInAsync(setup.Factory, Roles.Viewer);
        using (viewer)
        {
            (await viewer.GetAsync("/api/v1/admin/email")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await viewer.GetAsync("/api/v1/admin/email/outbox")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            using var put = await viewer.SendAsync(HttpMethod.Put, "/api/v1/admin/email", new { host = "x.test", port = 25, fromAddress = "a@example.test" });
            put.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
    }

    [Fact]
    public async Task TheTestMessage_IsSentAtOnce_OrExplainsWhyNot()
    {
        await using var setup = await SetupAsync();
        using var sent = await setup.Admin.PostAsync("/api/v1/admin/email/test", new { recipient = "me@example.test" });
        sent.StatusCode.Should().Be(HttpStatusCode.OK);
        var mail = setup.Smtp.Mails.Should().ContainSingle().Subject;
        mail.To.Should().Equal("me@example.test");
        mail.Parse().Subject.Should().Contain("BackupHub");

        using var wrong = await setup.Admin.PostAsync("/api/v1/admin/email/test", new { recipient = "not an address" });
        wrong.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        setup.Smtp.Refuse(1, 550);
        using var refused = await setup.Admin.PostAsync("/api/v1/admin/email/test", new { recipient = "me@example.test" });
        refused.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        (await CodeOf(refused)).Should().Be("send_failed");
        (await AuditAsync(setup.Factory, AuditAction.EmailTestSent)).Should().HaveCount(2);
    }

    [Fact]
    public async Task TheJobAlerts_AreValidated_AndKeptWithTheJob()
    {
        await using var setup = await SetupAsync();
        var jobId = await CreateJobAsync(setup, "Documents", new { onFailure = true, onSuccess = true, onLate = false, recipients = DuplicateRecipients, lateAfterHours = 30 });
        using var read = await setup.Admin.GetAsync($"/api/v1/jobs/{jobId}");
        var alerts = (await JsonOf(read)).GetProperty("alerts");
        alerts.GetProperty("onSuccess").GetBoolean().Should().BeTrue();
        alerts.GetProperty("onLate").GetBoolean().Should().BeFalse();
        alerts.GetProperty("lateAfterHours").GetInt32().Should().Be(30);
        alerts.GetProperty("recipients").EnumerateArray().Select(r => r.GetString()).Should().Equal("A@Example.test");

        using var bad = await setup.Admin.PostAsync("/api/v1/jobs", new
        {
            agentId = setup.Agent.AgentId,
            destinationId = setup.DestinationId,
            name = "Bad",
            sources = DocsSource,
            alerts = new { recipients = BadRecipients, lateAfterHours = 0 },
        });
        bad.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var errors = (await JsonOf(bad)).GetProperty("errors");
        errors.TryGetProperty("alerts.recipients", out _).Should().BeTrue();
        errors.TryGetProperty("alerts.lateAfterHours", out _).Should().BeTrue();

        // A job without alerts in the request has the defaults.
        var plain = await CreateJobAsync(setup, "Plain", null);
        using var plainRead = await setup.Admin.GetAsync($"/api/v1/jobs/{plain}");
        var defaults = (await JsonOf(plainRead)).GetProperty("alerts");
        defaults.GetProperty("onFailure").GetBoolean().Should().BeTrue();
        defaults.GetProperty("onSuccess").GetBoolean().Should().BeFalse();
        defaults.GetProperty("onLate").GetBoolean().Should().BeTrue();
        defaults.GetProperty("recipients").GetArrayLength().Should().Be(0);
    }
}
