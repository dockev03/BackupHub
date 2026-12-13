using System.Net;
using System.Text.Json;
using BackupHub.Contracts.V1;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Jobs;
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
/// Phase 08, sub-steps 08a-1 to 08a-3: the notification channels (F30, F31), the rules and their anti-burst settings, the
/// recovery, and the conditions the server watches itself (agent offline, certificate, account). A fake HTTP receiver
/// stands in for every outside service.
/// </summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class NotificationTests(PostgresFixture postgres)
{
    private const string SecretPath = "/hook/s3cr3t-path";
    private const string TelegramToken = "123456:ABCdefGHIjklMNOpqrSTUvwx-yz_0123";
    private static readonly object[] DocsSource = Paths("/srv/docs");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record Setup(ServerFactory Factory, ApiClient Admin, EnrolledTestAgent Agent, Guid DestinationId, FakeHttpReceiver Receiver, FakeSmtpServer Smtp) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Admin.Dispose();
            Agent.Dispose();
            await Factory.DisposeAsync();
            await Receiver.DisposeAsync();
            await Smtp.DisposeAsync();
        }

        public Task<int> DispatchAsync(DateTimeOffset? at = null) =>
            Factory.Services.GetRequiredService<NotificationDispatcher>().DispatchAsync(at ?? DateTimeOffset.UtcNow.AddHours(1), Ct);

        public Task<int> SweepAsync(DateTimeOffset at) =>
            Factory.Services.GetRequiredService<NotificationSweeper>().SweepAsync(at, Ct);
    }

    private async Task<Setup> SetupAsync(bool blockPrivateNetworks = false)
    {
        var receiver = await FakeHttpReceiver.StartAsync();
        var smtp = new FakeSmtpServer();
        var factory = await StartAsync(postgres, new Dictionary<string, string?>
        {
            ["BackupHub:PublicUrl"] = "https://backups.example.test",
            // The tests drive the dispatcher and the sweepers themselves.
            ["BackupHub:Alerts:DispatchInterval"] = "00:30:00",
            ["BackupHub:Alerts:LateCheckInterval"] = "01:00:00",
            ["BackupHub:Notifications:SweepInterval"] = "01:00:00",
            ["BackupHub:Notifications:TelegramApiBaseUrl"] = receiver.Url("/tg/"),
            ["BackupHub:Notifications:BlockPrivateNetworks"] = blockPrivateNetworks ? "true" : "false",
        });
        var (admin, _) = await SignedInAsync(factory);
        var agent = await AgentAsync(factory);
        var destination = await DestinationAsync(admin);
        using var saved = await admin.SendAsync(HttpMethod.Put, "/api/v1/admin/email", new
        {
            host = "127.0.0.1",
            port = smtp.Port,
            security = "none",
            fromAddress = "backups@example.test",
            fromName = "Backups",
        });
        saved.StatusCode.Should().Be(HttpStatusCode.OK);
        return new Setup(factory, admin, agent, destination, receiver, smtp);
    }

    private static async Task<Guid> ChannelAsync(Setup setup, string type, string? url = null, string? token = null, string? chatId = null, string[]? recipients = null, string name = "Ops")
    {
        using var response = await setup.Admin.PostAsync("/api/v1/notifications/channels", new { type, name, url, token, chatId, recipients });
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await JsonOf(response)).GetProperty("id").GetGuid();
    }

    private static async Task<Guid> RuleAsync(Setup setup, Guid channelId, string notificationEvent, object? filter = null, int? threshold = null, int? cooldownMinutes = null, int? groupSeconds = null)
    {
        using var response = await setup.Admin.PostAsync("/api/v1/notifications/rules", new
        {
            name = notificationEvent,
            @event = notificationEvent,
            channelId,
            filter,
            threshold,
            cooldownMinutes,
            groupSeconds,
        });
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await JsonOf(response)).GetProperty("id").GetGuid();
    }

    private static async Task<Guid> JobAsync(Setup setup, string name)
    {
        using var response = await setup.Admin.PostAsync("/api/v1/jobs", new
        {
            agentId = setup.Agent.AgentId,
            destinationId = setup.DestinationId,
            name,
            sources = DocsSource,
        });
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await JsonOf(response)).GetProperty("job").GetProperty("id").GetGuid();
    }

    private static async Task<List<JsonElement>> DeliveriesAsync(Setup setup)
    {
        using var response = await setup.Admin.GetAsync("/api/v1/notifications/deliveries");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return [.. (await JsonOf(response)).EnumerateArray().OrderBy(d => d.GetProperty("createdAt").GetDateTimeOffset())];
    }

    private static async Task<List<JsonElement>> QueuedAsync(Setup setup, int count)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            var deliveries = await DeliveriesAsync(setup);
            if (deliveries.Count >= count)
            {
                return deliveries;
            }

            DateTime.UtcNow.Should().BeBefore(deadline, $"{count} notification(s) should be queued within 10 s");
            await Task.Delay(50, Ct);
        }
    }

    private static string Event(JsonElement delivery) => delivery.GetProperty("event").GetString()!;

    private static JobEvent Failed(Guid jobId, string message = "boom") => new()
    {
        RunId = Guid.CreateVersion7().ToString(),
        JobId = jobId.ToString(),
        Type = JobEventType.Failed,
        Trigger = ProtoTrigger.Scheduled,
        TimestampUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        ErrorMessage = message,
    };

    private static JobEvent Succeeded(Guid jobId) => new()
    {
        RunId = Guid.CreateVersion7().ToString(),
        JobId = jobId.ToString(),
        Type = JobEventType.Succeeded,
        Trigger = ProtoTrigger.Scheduled,
        TimestampUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        Summary = new ProtoSummary { SnapshotId = new string('d', 64), FilesNew = 1, DataAddedBytes = 10, TotalFilesProcessed = 2, TotalBytesProcessed = 20, DurationMs = 1000 },
    };

    [Fact]
    public async Task AChannel_NeverShowsItsUrlOrToken_AndKeepsThemOnAnUpdate()
    {
        await using var setup = await SetupAsync();
        var channelId = await ChannelAsync(setup, "ntfy", setup.Receiver.Url(SecretPath), token: "tk_s3cr3t");

        using var list = await setup.Admin.GetAsync("/api/v1/notifications/channels");
        var body = await list.Content.ReadAsStringAsync(Ct);
        body.Should().NotContain("s3cr3t");
        var channel = JsonDocument.Parse(body).RootElement.EnumerateArray().Single(c => c.GetProperty("id").GetGuid() == channelId);
        channel.GetProperty("hasUrl").GetBoolean().Should().BeTrue();
        channel.GetProperty("hasToken").GetBoolean().Should().BeTrue();
        channel.GetProperty("urlHost").GetString().Should().Be("127.0.0.1");

        using var renamed = await setup.Admin.SendAsync(HttpMethod.Put, $"/api/v1/notifications/channels/{channelId}", new { name = "Renamed", enabled = true });
        renamed.StatusCode.Should().Be(HttpStatusCode.OK);
        (await renamed.Content.ReadAsStringAsync(Ct)).Should().NotContain("s3cr3t");

        using var test = await setup.Admin.PostAsync($"/api/v1/notifications/channels/{channelId}/test", new { });
        test.StatusCode.Should().Be(HttpStatusCode.OK);
        var request = setup.Receiver.Requests.Should().ContainSingle().Subject;
        request.Path.Should().Be("/hook/");
        request.Authorization.Should().Be("Bearer tk_s3cr3t");
        request.Json.GetProperty("topic").GetString().Should().Be("s3cr3t-path");

        var audits = (await AuditAsync(setup.Factory, AuditAction.NotificationChannelCreated))
            .Concat(await AuditAsync(setup.Factory, AuditAction.NotificationChannelUpdated))
            .Concat(await AuditAsync(setup.Factory, AuditAction.NotificationChannelTested))
            .ToList();
        audits.Should().HaveCount(3);
        audits.Should().AllSatisfy(a => (a.Details ?? string.Empty).Should().NotContain("s3cr3t"));
    }

    [Fact]
    public async Task OnlyAnAdministrator_ManagesTheNotifications()
    {
        await using var setup = await SetupAsync();
        var (viewer, _) = await SignedInAsync(setup.Factory, Roles.Viewer);
        using (viewer)
        {
            using var channels = await viewer.GetAsync("/api/v1/notifications/channels");
            channels.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            using var create = await viewer.PostAsync("/api/v1/notifications/channels", new { type = "webhook", name = "x", url = "https://example.org" });
            create.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
    }

    [Fact]
    public async Task AChannelInUse_TheDefaultOne_AndAJobsOwnRule_CannotBeRemovedHere()
    {
        await using var setup = await SetupAsync();
        var jobId = await JobAsync(setup, "Documents");
        var hook = await ChannelAsync(setup, "webhook", setup.Receiver.Url("/hook"));
        await RuleAsync(setup, hook, "runFailed");

        using var inUse = await setup.Admin.SendAsync(HttpMethod.Delete, $"/api/v1/notifications/channels/{hook}");
        inUse.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await CodeOf(inUse)).Should().Be("channel_in_use");

        using var list = await setup.Admin.GetAsync("/api/v1/notifications/channels");
        var email = (await JsonOf(list)).EnumerateArray().Single(c => c.GetProperty("isDefault").GetBoolean());
        email.GetProperty("type").GetString().Should().Be("email");
        using var deleteDefault = await setup.Admin.SendAsync(HttpMethod.Delete, $"/api/v1/notifications/channels/{email.GetProperty("id").GetGuid()}");
        deleteDefault.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await CodeOf(deleteDefault)).Should().Be("channel_default");

        using var rules = await setup.Admin.GetAsync("/api/v1/notifications/rules");
        var owned = (await JsonOf(rules)).EnumerateArray().Where(r => r.GetProperty("ownerJobId").ValueKind == JsonValueKind.String).ToList();
        owned.Select(r => r.GetProperty("event").GetString()).Should().BeEquivalentTo("runFailed", "runSucceeded", "jobLate");
        owned.Should().AllSatisfy(r => r.GetProperty("ownerJobId").GetGuid().Should().Be(jobId));
        using var deleteOwned = await setup.Admin.SendAsync(HttpMethod.Delete, $"/api/v1/notifications/rules/{owned[0].GetProperty("id").GetGuid()}");
        deleteOwned.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await CodeOf(deleteOwned)).Should().Be("rule_owned_by_job");
    }

    [Fact]
    public async Task EveryChannelType_SendsItsTest_InItsOwnFormat()
    {
        await using var setup = await SetupAsync();
        var channels = new (string Type, Guid Id)[]
        {
            ("webhook", await ChannelAsync(setup, "webhook", setup.Receiver.Url("/webhook"))),
            ("discord", await ChannelAsync(setup, "discord", setup.Receiver.Url("/discord"))),
            ("slack", await ChannelAsync(setup, "slack", setup.Receiver.Url("/slack"))),
            ("telegram", await ChannelAsync(setup, "telegram", token: TelegramToken, chatId: "-100123")),
            ("uptimeKuma", await ChannelAsync(setup, "uptimeKuma", setup.Receiver.Url("/api/push/abc?status=up&msg=OK&ping="))),
            ("healthchecks", await ChannelAsync(setup, "healthchecks", setup.Receiver.Url("/ping/uuid"))),
            ("email", await ChannelAsync(setup, "email", recipients: ["ops@example.test"])),
        };

        foreach (var (type, id) in channels)
        {
            using var test = await setup.Admin.PostAsync($"/api/v1/notifications/channels/{id}/test", new { });
            test.StatusCode.Should().Be(HttpStatusCode.OK, $"{type}: {await test.Content.ReadAsStringAsync(Ct)}");
        }

        var requests = setup.Receiver.Requests;
        var webhook = requests.Single(r => r.Path == "/webhook").Json;
        webhook.GetProperty("version").GetInt32().Should().Be(1);
        webhook.GetProperty("event").GetString().Should().Be("test");
        webhook.GetProperty("productName").GetString().Should().NotBeNullOrEmpty();
        var discord = requests.Single(r => r.Path == "/discord").Json;
        discord.GetProperty("content").GetString().Should().NotBeNullOrEmpty();
        discord.GetProperty("allowed_mentions").GetProperty("parse").GetArrayLength().Should().Be(0);
        requests.Single(r => r.Path == "/slack").Json.GetProperty("text").GetString().Should().NotBeNullOrEmpty();
        var telegram = requests.Single(r => r.Path == $"/tg/bot{TelegramToken}/sendMessage").Json;
        telegram.GetProperty("chat_id").GetString().Should().Be("-100123");
        var kuma = requests.Single(r => r.Path == "/api/push/abc");
        kuma.Method.Should().Be("GET");
        kuma.Query.Should().Contain("status=up").And.NotContain("msg=OK");
        requests.Single(r => r.Path == "/ping/uuid").Method.Should().Be("POST");
        setup.Smtp.Mails.Should().ContainSingle().Which.To.Should().Equal("ops@example.test");
    }

    [Fact]
    public async Task AFailedTest_SaysWhy_WithoutFollowingARedirect()
    {
        await using var setup = await SetupAsync();
        var hook = await ChannelAsync(setup, "webhook", setup.Receiver.Url("/moved"));
        setup.Receiver.Answer = () => (302, setup.Receiver.Url("/elsewhere"));

        using var test = await setup.Admin.PostAsync($"/api/v1/notifications/channels/{hook}/test", new { });

        test.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        var problem = await test.Content.ReadAsStringAsync(Ct);
        problem.Should().Contain("\"redirect_refused_302\"");
        setup.Receiver.Requests.Should().ContainSingle().Which.Path.Should().Be("/moved");
    }

    [Fact]
    public async Task WithPrivateNetworksBlocked_ALocalUrl_IsRefused()
    {
        await using var setup = await SetupAsync(blockPrivateNetworks: true);
        var hook = await ChannelAsync(setup, "webhook", setup.Receiver.Url("/hook"));

        using var test = await setup.Admin.PostAsync($"/api/v1/notifications/channels/{hook}/test", new { });

        test.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await CodeOf(test)).Should().Be("private_network_blocked");
        setup.Receiver.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task AFailure_IsReportedOnce_WithinTheCooldown_ThenOneRecovery_WithoutItsSecrets()
    {
        await using var setup = await SetupAsync();
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);
        var jobId = await JobAsync(setup, "Documents");
        var hook = await ChannelAsync(setup, "webhook", setup.Receiver.Url("/hook"));
        await RuleAsync(setup, hook, "runFailed");

        await agent.SendAsync(new AgentMessage { JobEvent = Failed(jobId, "Fatal: rclone:https://alice:hunter2@drive.example/repo, password=hunter2") });
        await QueuedAsync(setup, 1);
        await agent.SendAsync(new AgentMessage { JobEvent = Failed(jobId, "boom again") });
        await agent.SendAsync(new AgentMessage { JobEvent = Succeeded(jobId) });
        var deliveries = await QueuedAsync(setup, 2);
        await Task.Delay(200, Ct);
        deliveries = await DeliveriesAsync(setup);
        deliveries.Select(Event).Should().Equal("runFailed", "recovered");

        (await setup.DispatchAsync()).Should().Be(2);
        var requests = setup.Receiver.Requests;
        requests.Should().HaveCount(2);
        requests.Should().AllSatisfy(r => r.Body.Should().NotContain("hunter2"));
        requests[0].Json.GetProperty("severity").GetString().Should().Be("danger");
        requests[0].Json.GetProperty("items")[0].GetProperty("error").GetString().Should().Contain("***");
        requests[1].Json.GetProperty("event").GetString().Should().Be("recovered");
        (await DeliveriesAsync(setup)).Should().AllSatisfy(d => d.GetProperty("status").GetString().Should().Be("sent"));
    }

    [Fact]
    public async Task TheCooldown_HoldsBackIdenticalNotifications()
    {
        await using var setup = await SetupAsync();
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);
        var jobId = await JobAsync(setup, "Documents");
        var other = await JobAsync(setup, "Other");
        var hook = await ChannelAsync(setup, "webhook", setup.Receiver.Url("/hook"));
        await RuleAsync(setup, hook, "runSucceeded", cooldownMinutes: 30);

        await agent.SendAsync(new AgentMessage { JobEvent = Succeeded(jobId) });
        await agent.SendAsync(new AgentMessage { JobEvent = Succeeded(jobId) });
        await agent.SendAsync(new AgentMessage { JobEvent = Succeeded(other) });
        await QueuedAsync(setup, 2);
        await Task.Delay(200, Ct);

        (await DeliveriesAsync(setup)).SelectMany(d => d.GetProperty("subjects").EnumerateArray().Select(s => s.GetString()))
            .Should().BeEquivalentTo("Documents", "Other");
    }

    [Fact]
    public async Task ABurst_IsGroupedIntoOneMessage()
    {
        await using var setup = await SetupAsync();
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);
        var first = await JobAsync(setup, "First");
        var second = await JobAsync(setup, "Second");
        var hook = await ChannelAsync(setup, "webhook", setup.Receiver.Url("/hook"));
        await RuleAsync(setup, hook, "runFailed", groupSeconds: 120);

        await agent.SendAsync(new AgentMessage { JobEvent = Failed(first) });
        await agent.SendAsync(new AgentMessage { JobEvent = Failed(second) });
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while ((await DeliveriesAsync(setup)) is not [var grouped] || grouped.GetProperty("subjects").GetArrayLength() < 2)
        {
            DateTime.UtcNow.Should().BeBefore(deadline);
            await Task.Delay(50, Ct);
        }

        // Still gathering its burst: not sent before its window closes.
        (await setup.DispatchAsync(DateTimeOffset.UtcNow.AddSeconds(30))).Should().Be(0);
        (await setup.DispatchAsync(DateTimeOffset.UtcNow.AddMinutes(5))).Should().Be(1);
        var payload = setup.Receiver.Requests.Should().ContainSingle().Subject.Json;
        payload.GetProperty("items").GetArrayLength().Should().Be(2);
    }

    [Fact]
    public async Task TheFilters_ByJobAndByGroup_PickTheRules()
    {
        await using var setup = await SetupAsync();
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);
        var watched = await JobAsync(setup, "Watched");
        var other = await JobAsync(setup, "Other");
        using var group = await setup.Admin.PostAsync("/api/v1/agent-groups", new { name = "Production" });
        group.StatusCode.Should().Be(HttpStatusCode.Created);
        var groupId = (await JsonOf(group)).GetProperty("id").GetGuid();
        using var emptyGroup = await setup.Admin.PostAsync("/api/v1/agent-groups", new { name = "Empty" });
        var emptyGroupId = (await JsonOf(emptyGroup)).GetProperty("id").GetGuid();
        using var assigned = await setup.Admin.SendAsync(HttpMethod.Put, $"/api/v1/agents/{setup.Agent.AgentId}/groups", new { ids = new[] { groupId } });
        assigned.IsSuccessStatusCode.Should().BeTrue();

        var byJob = await ChannelAsync(setup, "webhook", setup.Receiver.Url("/job"), name: "Job");
        var byGroup = await ChannelAsync(setup, "webhook", setup.Receiver.Url("/group"), name: "Group");
        var byEmptyGroup = await ChannelAsync(setup, "webhook", setup.Receiver.Url("/empty"), name: "Empty");
        await RuleAsync(setup, byJob, "runFailed", new { jobIds = new[] { watched } });
        await RuleAsync(setup, byGroup, "runFailed", new { groupIds = new[] { groupId } });
        await RuleAsync(setup, byEmptyGroup, "runFailed", new { groupIds = new[] { emptyGroupId } });

        await agent.SendAsync(new AgentMessage { JobEvent = Failed(other) });
        await agent.SendAsync(new AgentMessage { JobEvent = Failed(watched) });
        await QueuedAsync(setup, 3);
        await Task.Delay(200, Ct);

        var deliveries = await DeliveriesAsync(setup);
        deliveries.Select(d => (d.GetProperty("channelName").GetString(), d.GetProperty("subjects")[0].GetString()))
            .Should().BeEquivalentTo([("Group", "Other"), ("Job", "Watched"), ("Group", "Watched")]);
    }

    [Fact]
    public async Task AMonitor_HearsOfEveryRunOfItsJob()
    {
        await using var setup = await SetupAsync();
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);
        var jobId = await JobAsync(setup, "Documents");
        var kuma = await ChannelAsync(setup, "uptimeKuma", setup.Receiver.Url("/api/push/abc"), name: "Kuma");
        var checks = await ChannelAsync(setup, "healthchecks", setup.Receiver.Url("/ping/uuid"), name: "Checks");
        foreach (var channel in new[] { kuma, checks })
        {
            await RuleAsync(setup, channel, "runSucceeded", new { jobIds = new[] { jobId } });
            await RuleAsync(setup, channel, "runFailed", new { jobIds = new[] { jobId } });
        }

        await agent.SendAsync(new AgentMessage { JobEvent = Succeeded(jobId) });
        await QueuedAsync(setup, 2);
        await setup.DispatchAsync();
        await agent.SendAsync(new AgentMessage { JobEvent = Failed(jobId) });
        await QueuedAsync(setup, 4);
        await setup.DispatchAsync();

        var requests = setup.Receiver.Requests;
        requests.Where(r => r.Path == "/api/push/abc").Select(r => r.Query.Contains("status=up", StringComparison.Ordinal) ? "up" : "down")
            .Should().Equal("up", "down");
        requests.Where(r => r.Path.StartsWith("/ping/uuid", StringComparison.Ordinal)).Select(r => r.Path)
            .Should().Equal("/ping/uuid", "/ping/uuid/fail");
    }

    [Fact]
    public async Task AnAgentOffline_IsReportedOnce_ThenBackOnline()
    {
        await using var setup = await SetupAsync();
        var hook = await ChannelAsync(setup, "webhook", setup.Receiver.Url("/hook"));
        await RuleAsync(setup, hook, "agentOffline", threshold: 15, cooldownMinutes: 0);
        var now = DateTimeOffset.UtcNow;

        (await setup.SweepAsync(now.AddMinutes(10))).Should().Be(0);
        (await setup.SweepAsync(now.AddMinutes(20))).Should().Be(1);
        (await setup.SweepAsync(now.AddMinutes(40))).Should().Be(0);
        // Seen a moment ago: back online.
        (await setup.SweepAsync(now)).Should().Be(1);

        (await DeliveriesAsync(setup)).Select(Event).Should().Equal("agentOffline", "agentOnline");
        await setup.DispatchAsync();
        setup.Receiver.Requests.Select(r => r.Json.GetProperty("event").GetString()).Should().Equal("agentOffline", "agentOnline");
    }

    [Fact]
    public async Task ACertificateCloseToItsEnd_AndANearlyFullAccount_AreReportedOnce()
    {
        await using var setup = await SetupAsync();
        await JobAsync(setup, "Documents");
        var hook = await ChannelAsync(setup, "webhook", setup.Receiver.Url("/hook"));
        await RuleAsync(setup, hook, "certificateExpiring", threshold: 30);
        await RuleAsync(setup, hook, "quotaNearlyFull", threshold: 80);

        DateTimeOffset notAfter;
        await using (var scope = TestTenants.Scope(setup.Factory))
        {
            var db = scope.ServiceProvider.GetRequiredService<BackupHubDbContext>();
            notAfter = (await db.AgentCertificates.AsNoTracking().Where(c => c.AgentId == setup.Agent.AgentId).ToListAsync(Ct)).Max(c => c.NotAfter);
            var repository = await db.Repositories.AsNoTracking().SingleAsync(r => r.DestinationId == setup.DestinationId, Ct);
            db.RepositoryStats.Add(RepositoryStats.TryCreate(Guid.CreateVersion7(), repository.Id, DateTimeOffset.UtcNow, 10, 10, 1, 1_000, 900, 100, 0)!);
            await db.SaveChangesAsync(Ct);
        }

        (await setup.SweepAsync(notAfter.AddDays(-40))).Should().Be(1, "only the account is nearly full");
        (await setup.SweepAsync(notAfter.AddDays(-10))).Should().Be(1, "the certificate ends within 30 days");
        (await setup.SweepAsync(notAfter.AddDays(-5))).Should().Be(0);

        (await DeliveriesAsync(setup)).Select(Event).Should().Equal("quotaNearlyFull", "certificateExpiring");
    }
}
