using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using BackupHub.Contracts.V1;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Notifications;
using BackupHub.Domain.Security;
using BackupHub.Infrastructure.Alerts;
using BackupHub.Infrastructure.Notifications;
using BackupHub.Infrastructure.Persistence;
using BackupHub.Server.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static BackupHub.Server.IntegrationTests.Infrastructure.JobTestKit;
using ProtoTrigger = BackupHub.Contracts.V1.RunTrigger;

namespace BackupHub.Server.IntegrationTests;

/// <summary>
/// Phase 08, sub-step 08b-1 (W03): the notification templates by event, language and kind of channel, their preview on
/// sample data, the reset to the default template, and the isolation of the tags (S13): a template reaches nothing but the
/// data model it is given, and cannot exhaust the server.
/// </summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class MessageTemplateTests(PostgresFixture postgres)
{
    private const string Templates = "/api/v1/notifications/templates";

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

        public Task<int> DispatchAsync() =>
            Factory.Services.GetRequiredService<NotificationDispatcher>().DispatchAsync(DateTimeOffset.UtcNow.AddHours(1), Ct);
    }

    private async Task<Setup> SetupAsync()
    {
        var receiver = await FakeHttpReceiver.StartAsync();
        var smtp = new FakeSmtpServer();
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
        using var saved = await admin.SendAsync(HttpMethod.Put, "/api/v1/admin/email", new
        {
            host = "127.0.0.1",
            port = smtp.Port,
            security = "none",
            fromAddress = "backups@example.test",
        });
        saved.StatusCode.Should().Be(HttpStatusCode.OK);
        return new Setup(factory, admin, agent, destination, receiver, smtp);
    }

    private static async Task<Guid> ChannelAsync(Setup setup, string type, string? url = null, string[]? recipients = null)
    {
        using var response = await setup.Admin.PostAsync("/api/v1/notifications/channels", new { type, name = type, url, recipients });
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await JsonOf(response)).GetProperty("id").GetGuid();
    }

    private static async Task RuleAsync(Setup setup, Guid channelId, string notificationEvent)
    {
        using var response = await setup.Admin.PostAsync("/api/v1/notifications/rules", new { name = notificationEvent, @event = notificationEvent, channelId, cooldownMinutes = 0 });
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
    }

    private static async Task<Guid> JobAsync(Setup setup, string name)
    {
        using var response = await setup.Admin.PostAsync("/api/v1/jobs", new { agentId = setup.Agent.AgentId, destinationId = setup.DestinationId, name, sources = Paths("/srv/docs") });
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await JsonOf(response)).GetProperty("job").GetProperty("id").GetGuid();
    }

    private static JobEvent Failed(Guid jobId, string message) => new()
    {
        RunId = Guid.CreateVersion7().ToString(),
        JobId = jobId.ToString(),
        Type = JobEventType.Failed,
        Trigger = ProtoTrigger.Scheduled,
        TimestampUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        ErrorMessage = message,
    };

    private static async Task WaitQueuedAsync(Setup setup, int count)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            using var response = await setup.Admin.GetAsync("/api/v1/notifications/deliveries");
            if ((await JsonOf(response)).GetArrayLength() >= count)
            {
                return;
            }

            DateTime.UtcNow.Should().BeBefore(deadline, $"{count} notification(s) should be queued within 10 s");
            await Task.Delay(50, Ct);
        }
    }

    private static Task<HttpResponseMessage> PreviewAsync(ApiClient admin, string kind, string? subject, string? html, string text, string notificationEvent = "runFailed", string locale = "en") =>
        admin.PostAsync($"{Templates}/preview", new { @event = notificationEvent, locale, kind, subject, html, text });

    [Fact]
    public async Task EveryEvent_HasItsTemplates_ByLanguageAndKind_TheDefaultOnesFirst()
    {
        await using var setup = await SetupAsync();

        using var list = await setup.Admin.GetAsync(Templates);
        list.StatusCode.Should().Be(HttpStatusCode.OK);
        var templates = (await JsonOf(list)).EnumerateArray().ToList();
        templates.Should().HaveCount(MessageTemplate.Events.Count * 2 * 2);
        templates.Should().AllSatisfy(t => t.GetProperty("customized").GetBoolean().Should().BeFalse());

        using var email = await setup.Admin.GetAsync($"{Templates}/runFailed/fr/email");
        var body = await JsonOf(email);
        body.GetProperty("customized").GetBoolean().Should().BeFalse();
        body.GetProperty("source").GetProperty("subject").GetString().Should().Be("{{ subject }}");
        body.GetProperty("source").GetProperty("html").GetString().Should().Contain("{{ accent }}").And.Be(body.GetProperty("default").GetProperty("html").GetString());
        body.GetProperty("variables").EnumerateArray().Select(v => v.GetString()).Should().Contain(["items[].error", "rows[].label", "productName"]);

        using var chat = await setup.Admin.GetAsync($"{Templates}/agentOffline/en/text");
        var chatBody = await JsonOf(chat);
        chatBody.GetProperty("source").GetProperty("subject").ValueKind.Should().Be(JsonValueKind.Null);
        chatBody.GetProperty("source").GetProperty("text").GetString().Should().Contain("{{ title }}");

        foreach (var unknown in new[] { "nope/fr/email", "runFailed/de/email", "runFailed/fr/webhook" })
        {
            using var missing = await setup.Admin.GetAsync($"{Templates}/{unknown}");
            missing.StatusCode.Should().Be(HttpStatusCode.NotFound, unknown);
        }
    }

    [Fact]
    public async Task ATemplate_IsCheckedBeforeItIsSaved_ThenResetToTheDefault_AndBothAreAudited()
    {
        await using var setup = await SetupAsync();

        using var invalid = await setup.Admin.SendAsync(HttpMethod.Put, $"{Templates}/runFailed/fr/email", new { subject = "{{ subject }}", html = "<p>{% if %}</p>", text = "ok" });
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await JsonOf(invalid)).GetProperty("errors").GetProperty("html").GetArrayLength().Should().Be(1);

        using var saved = await setup.Admin.SendAsync(HttpMethod.Put, $"{Templates}/runFailed/fr/email", new
        {
            subject = "Alerte : {{ items[0].job }}",
            html = "<h1>{{ title }}</h1>",
            text = "{{ intro }}",
        });
        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync(Ct));
        (await JsonOf(saved)).GetProperty("customized").GetBoolean().Should().BeTrue();

        using var read = await setup.Admin.GetAsync($"{Templates}/runFailed/fr/email");
        var body = await JsonOf(read);
        body.GetProperty("source").GetProperty("subject").GetString().Should().Be("Alerte : {{ items[0].job }}");
        body.GetProperty("default").GetProperty("subject").GetString().Should().Be("{{ subject }}");

        using var reset = await setup.Admin.SendAsync(HttpMethod.Delete, $"{Templates}/runFailed/fr/email");
        reset.StatusCode.Should().Be(HttpStatusCode.OK);
        (await JsonOf(reset)).GetProperty("customized").GetBoolean().Should().BeFalse();
        using var list = await setup.Admin.GetAsync(Templates);
        (await JsonOf(list)).EnumerateArray().Should().AllSatisfy(t => t.GetProperty("customized").GetBoolean().Should().BeFalse());

        await using var scope = TestTenants.Scope(setup.Factory);
        var db = scope.ServiceProvider.GetRequiredService<BackupHubDbContext>();
        var audits = await db.AuditEntries.AsNoTracking()
            .Where(e => e.Action == AuditAction.NotificationTemplateUpdated || e.Action == AuditAction.NotificationTemplateReset)
            .OrderBy(e => e.Timestamp)
            .ToListAsync(Ct);
        audits.Select(a => a.Action).Should().Equal(AuditAction.NotificationTemplateUpdated, AuditAction.NotificationTemplateReset);
        audits.Should().AllSatisfy(a => a.Target.Should().Be("runFailed/fr/email"));
        audits.Should().AllSatisfy(a => a.Details.Should().NotContain("Alerte"));
    }

    [Fact]
    public async Task APreview_RendersTheSampleData_InTheChosenLanguage_WithoutSavingAnything()
    {
        await using var setup = await SetupAsync();

        using var preview = await PreviewAsync(setup.Admin, "email", "[{{ productName }}] {{ items[0].job }}", "<p>{{ intro }}</p><p>{{ items[0].error }}</p>", "{{ title }} / {{ items[0].agent }} / {{ count }}");

        preview.StatusCode.Should().Be(HttpStatusCode.OK, await preview.Content.ReadAsStringAsync(Ct));
        var body = await JsonOf(preview);
        body.GetProperty("subject").GetString().Should().EndWith("] Documents");
        body.GetProperty("html").GetString().Should().Contain("vps-01").And.Contain("connection refused");
        body.GetProperty("text").GetString().Should().Be("Backup failed / vps-01 / 1");

        using var french = await PreviewAsync(setup.Admin, "text", null, null, "{{ title }}", locale: "fr");
        (await JsonOf(french)).GetProperty("text").GetString().Should().Be("Sauvegarde en échec");

        using var list = await setup.Admin.GetAsync(Templates);
        (await JsonOf(list)).EnumerateArray().Should().AllSatisfy(t => t.GetProperty("customized").GetBoolean().Should().BeFalse());
    }

    [Theory]
    [InlineData("{% include 'appsettings.json' %}")]
    [InlineData("{% render 'secret' %}")]
    [InlineData("{% capture s %}x{% endcapture %}{{ s }}")]
    [InlineData("{% liquid echo title %}")]
    [InlineData("{% for i in (1..100000000) %}x{% endfor %}")]
    [InlineData("{% assign r = (1..100000000) %}{{ r.size }}")]
    [InlineData("{{ intro | raw }}")]
    [InlineData("{{ intro | no_such_filter }}")]
    // 64 doublings of a string, stopped at the bound of a filter's result.
    [InlineData("{% assign s = 'abcdefgh' %}{% for a in rows %}{% for b in rows %}{% assign s = s | append: s %}{% endfor %}{% endfor %}{{ s.size }}")]
    // About 4 MiB of output, stopped at the bound of the message.
    [InlineData("{% for a in rows %}{% for b in rows %}{% for c in rows %}{% for d in rows %}{{ intro }}{{ intro }}{{ intro }}{{ intro }}{{ intro }}{{ intro }}{{ intro }}{{ intro }}{% endfor %}{% endfor %}{% endfor %}{% endfor %}")]
    // Past the bound of the steps.
    [InlineData("{% for a in rows %}{% for b in rows %}{% for c in rows %}{% for d in rows %}{% for e in rows %}{% for f in rows %}.{% endfor %}{% endfor %}{% endfor %}{% endfor %}{% endfor %}{% endfor %}")]
    public async Task ATemplate_ThatReachesOutside_OrWouldExhaustTheServer_IsRefused_Quickly(string text)
    {
        await using var setup = await SetupAsync();
        var watch = Stopwatch.StartNew();

        using var preview = await PreviewAsync(setup.Admin, "text", null, null, text);
        using var save = await setup.Admin.SendAsync(HttpMethod.Put, $"{Templates}/runFailed/en/text", new { text });

        preview.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        save.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var reasons = (await JsonOf(save)).GetProperty("errors").GetProperty("text");
        reasons.GetArrayLength().Should().Be(1);
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ATemplate_SeesOnlyItsDataModel_AnyOtherMemberReadsAsEmpty()
    {
        await using var setup = await SetupAsync();

        using var preview = await PreviewAsync(
            setup.Admin,
            "text",
            null,
            null,
            "[{{ items[0].GetType }}][{{ title.Length }}][{{ items[0].jobId }}][{{ items[0].runId }}][{{ brand }}][{{ options }}][{{ db }}][{{ rows[0].GetHashCode }}][{{ title.size }}]");

        preview.StatusCode.Should().Be(HttpStatusCode.OK, await preview.Content.ReadAsStringAsync(Ct));
        (await JsonOf(preview)).GetProperty("text").GetString().Should().Be("[][][][][][][][][13]");
    }

    [Fact]
    public async Task ACustomTemplate_WritesTheEmail_AndTheChatMessage_TheValuesEscapedInHtml_AndCleaned()
    {
        await using var setup = await SetupAsync();
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);
        var jobId = await JobAsync(setup, "Documents");
        await RuleAsync(setup, await ChannelAsync(setup, "email", recipients: ["ops@example.test"]), "runFailed");
        await RuleAsync(setup, await ChannelAsync(setup, "discord", setup.Receiver.Url("/discord")), "runFailed");
        await RuleAsync(setup, await ChannelAsync(setup, "slack", setup.Receiver.Url("/slack")), "runFailed");
        using (var email = await setup.Admin.SendAsync(HttpMethod.Put, $"{Templates}/runFailed/fr/email", new
        {
            subject = "PANNE {{ items[0].job }} sur {{ items[0].agent }}",
            html = "<div class=\"custom\">{{ items[0].error }}</div>",
            text = "Texte : {{ items[0].error }}",
        }))
        {
            email.StatusCode.Should().Be(HttpStatusCode.OK, await email.Content.ReadAsStringAsync(Ct));
        }

        using (var chat = await setup.Admin.SendAsync(HttpMethod.Put, $"{Templates}/runFailed/fr/text", new { text = "{{ statusLabel }} | {{ items[0].job }} | {{ items[0].error }}" }))
        {
            chat.StatusCode.Should().Be(HttpStatusCode.OK, await chat.Content.ReadAsStringAsync(Ct));
        }

        await agent.SendAsync(new AgentMessage { JobEvent = Failed(jobId, "<script>alert(1)</script> password=hunter2") });
        await WaitQueuedAsync(setup, 3);
        (await setup.DispatchAsync()).Should().Be(3);

        var mail = setup.Smtp.Mails.Should().ContainSingle().Subject.Parse();
        mail.Subject.Should().Be("PANNE Documents sur vps-01");
        mail.HtmlBody!.Should().Contain("<div class=\"custom\">").And.Contain("&lt;script&gt;").And.NotContain("<script>").And.NotContain("hunter2");
        mail.TextBody!.Trim().Should().StartWith("Texte : <script>alert(1)</script> password=***");
        var discord = setup.Receiver.Requests.Single(r => r.Path == "/discord").Json.GetProperty("content").GetString();
        discord.Should().Be("Échec | Documents | <script>alert(1)</script> password=***");
        // Slack still escapes what it reads as markup, whatever the template wrote.
        setup.Receiver.Requests.Single(r => r.Path == "/slack").Json.GetProperty("text").GetString().Should().StartWith("Échec | Documents | &lt;script&gt;");
    }

    [Fact]
    public async Task ACustomTemplate_ThatFailsWhenSending_GivesWayToTheDefaultOne()
    {
        await using var setup = await SetupAsync();
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);
        var jobId = await JobAsync(setup, "Documents");
        await RuleAsync(setup, await ChannelAsync(setup, "discord", setup.Receiver.Url("/discord")), "runFailed");
        // Stored as an older server or a manual change could have left it: the API would refuse it.
        await using (var scope = TestTenants.Scope(setup.Factory))
        {
            var db = scope.ServiceProvider.GetRequiredService<BackupHubDbContext>();
            db.MessageTemplates.Add(MessageTemplate.Create(Guid.CreateVersion7(), NotificationEvent.RunFailed, "fr", TemplateKind.Text, new ValidTemplate(null, null, "{% include 'x' %}"), DateTimeOffset.UtcNow));
            await db.SaveChangesAsync(Ct);
        }

        await agent.SendAsync(new AgentMessage { JobEvent = Failed(jobId, "boom") });
        await WaitQueuedAsync(setup, 1);
        (await setup.DispatchAsync()).Should().Be(1);

        setup.Receiver.Requests.Single().Json.GetProperty("content").GetString().Should().StartWith("Sauvegarde en échec\n");
    }

    [Fact]
    public async Task TheDefaultChatTemplate_WritesTheSameTextAsBefore()
    {
        await using var setup = await SetupAsync();
        await using var scope = TestTenants.Scope(setup.Factory);
        var renderer = scope.ServiceProvider.GetRequiredService<NotificationRenderer>();
        NotificationModel[] items =
        [
            new()
            {
                JobName = "Documents",
                AgentName = "vps-01",
                JobId = Guid.CreateVersion7(),
                RunId = Guid.CreateVersion7(),
                StartedAt = DateTimeOffset.UnixEpoch,
                FinishedAt = DateTimeOffset.UnixEpoch.AddMinutes(3),
                DurationMs = 180_000,
                Error = "boom",
            },
        ];

        foreach (var (notificationEvent, list) in new[] { (NotificationEvent.RunFailed, items), (NotificationEvent.RunFailed, [items[0], items[0] with { JobName = "Mails" }]), (NotificationEvent.AgentOnline, items) })
        {
            var view = await renderer.BuildAsync(notificationEvent, list, null, Ct);

            (await renderer.RenderChatAsync(view, notificationEvent, 4000, Ct)).Should().Be(PlainTextBefore08b(view));
        }

        var test = await renderer.BuildAsync(NotificationEvent.Test, [new NotificationModel()], "Ops", Ct);
        (await renderer.RenderChatAsync(test, NotificationEvent.Test, 4000, Ct)).Should().Be(PlainTextBefore08b(test));
    }

    [Fact]
    public async Task TheTemplates_OfATenant_AreItsOwn()
    {
        await using var setup = await SetupAsync();
        using var saved = await setup.Admin.SendAsync(HttpMethod.Put, $"{Templates}/runFailed/fr/text", new { text = "{{ title }}" });
        saved.StatusCode.Should().Be(HttpStatusCode.OK);
        var other = await TestTenants.CreateAsync(setup.Factory, "Other");

        await using var scope = TestTenants.Scope(setup.Factory, other);
        var db = scope.ServiceProvider.GetRequiredService<BackupHubDbContext>();
        (await db.MessageTemplates.CountAsync(Ct)).Should().Be(0);
        var (otherAdmin, _) = await SignedInAsync(setup.Factory, Roles.Admin, other);
        using (otherAdmin)
        {
            using var read = await otherAdmin.GetAsync($"{Templates}/runFailed/fr/text");
            (await JsonOf(read)).GetProperty("customized").GetBoolean().Should().BeFalse();
        }
    }

    [Fact]
    public async Task OnlyAnAdministrator_ReadsOrChangesTheTemplates()
    {
        await using var setup = await SetupAsync();
        var (viewer, _) = await SignedInAsync(setup.Factory, Roles.Viewer);
        using (viewer)
        {
            using var list = await viewer.GetAsync(Templates);
            list.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            using var preview = await PreviewAsync(viewer, "text", null, null, "{{ title }}");
            preview.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
    }

    /// <summary>The chat text of sub-steps 08a-1 to 08a-4, written by hand: the default template must not change it.</summary>
    private static string PlainTextBefore08b(MailView view)
    {
        var text = new StringBuilder();
        text.Append(view.Title).Append('\n').Append(view.Intro);
        if (view.Rows.Count > 0)
        {
            text.Append('\n');
            foreach (var row in view.Rows)
            {
                text.Append('\n').Append(row.Label).Append(": ").Append(row.Value);
            }
        }

        if (view.Link.Length > 0)
        {
            text.Append("\n\n").Append(view.Link);
        }

        return text.ToString();
    }
}
