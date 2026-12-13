using System.Net;
using System.Text.Json;
using BackupHub.Contracts.V1;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Maintenance;
using BackupHub.Infrastructure.Jobs;
using BackupHub.Infrastructure.Maintenance;
using BackupHub.Infrastructure.Persistence;
using BackupHub.Server.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static BackupHub.Server.IntegrationTests.Infrastructure.JobTestKit;

namespace BackupHub.Server.IntegrationTests;

/// <summary>
/// Phase 07, sub-step 07b: integrity checks of the repositories (F20), restore tests of the jobs (F23) and the protected
/// deletion of snapshots (F26, S15). Operations go to the job's agent in its run slot and come back as events under
/// their own id; the maintenance pass starts the due ones; deletions wait their grace period, ask for a TOTP code and
/// never take a snapshot younger than the tenant's minimum age. Everything is audited (S7) and tenant-scoped (S19).
/// </summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class MaintenanceTests(PostgresFixture postgres)
{
    private const string OldId = "1111111111111111111111111111111111111111111111111111111111111111";
    private const string YoungId = "2222222222222222222222222222222222222222222222222222222222222222";
    private const string UnknownId = "3333333333333333333333333333333333333333333333333333333333333333";
    private const string Pack = "abababababababababababababababababababababababababababababababab";
    private static readonly string[] Old = [OldId];
    private static readonly string[] OldAndYoung = [OldId, YoungId];
    private static readonly string[] Unknown = [UnknownId];
    private static readonly string[] ShortId = ["11111111"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record Setup(ServerFactory Factory, ApiClient Admin, TestUser User, EnrolledTestAgent Agent, Guid JobId) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Admin.Dispose();
            Agent.Dispose();
            await Factory.DisposeAsync();
        }
    }

    private static async Task<Setup> ArrangeAsync(PostgresFixture postgres)
    {
        var factory = await StartAsync(postgres);
        var (admin, user) = await SignedInAsync(factory);
        var agent = await AgentAsync(factory);
        var destination = await DestinationAsync(admin);
        var job = await JobAsync(admin, agent.AgentId, destination, sources: ["/srv/docs"]);
        return new Setup(factory, admin, user, agent, job.GetProperty("job").GetProperty("id").GetGuid());
    }

    /// <summary>A run that created the repository: until then, nothing can be checked or tested.</summary>
    private static async Task InitializeAsync(Setup setup, FakeAgent agent)
    {
        var runId = Guid.CreateVersion7().ToString();
        var started = new JobEvent { RunId = runId, JobId = setup.JobId.ToString(), Type = JobEventType.Started, Trigger = RunTrigger.Manual, TimestampUnixMs = Now() };
        var succeeded = started.Clone();
        succeeded.Type = JobEventType.Succeeded;
        succeeded.Summary = new RunSummary { SnapshotId = "4f6c1b2a", RepositoryInitialized = true };
        await agent.SendAsync(new AgentMessage { JobEvent = started });
        await agent.SendAsync(new AgentMessage { JobEvent = succeeded });
        await EventuallyAsync(async () => (await IntegrityListAsync(setup)).Single().GetProperty("initialized").GetBoolean());
    }

    /// <summary>A webhook rule per event: what the maintenance announces is queued for it (phase 08).</summary>
    private static async Task WatchAsync(Setup setup, params string[] events)
    {
        using var channel = await setup.Admin.PostAsync("/api/v1/notifications/channels", new { type = "webhook", name = "Maintenance", url = "https://hooks.example.test/maintenance" });
        channel.StatusCode.Should().Be(HttpStatusCode.Created);
        var channelId = (await JsonOf(channel)).GetProperty("id").GetGuid();
        foreach (var notificationEvent in events)
        {
            using var rule = await setup.Admin.PostAsync("/api/v1/notifications/rules", new { @event = notificationEvent, channelId });
            rule.StatusCode.Should().Be(HttpStatusCode.Created);
        }
    }

    private static async Task<List<string>> NotifiedAsync(Setup setup) =>
        [.. (await JsonOf(await setup.Admin.GetAsync("/api/v1/notifications/deliveries"))).EnumerateArray().Select(d => d.GetProperty("event").GetString()!)];

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static async Task<List<JsonElement>> IntegrityListAsync(Setup setup) =>
        [.. (await JsonOf(await setup.Admin.GetAsync("/api/v1/repositories/integrity"))).EnumerateArray()];

    private static async Task EventuallyAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!await condition())
        {
            DateTime.UtcNow.Should().BeBefore(deadline, "the condition should be met within 10 s");
            await Task.Delay(50, Ct);
        }
    }

    private static CommandResponse Accepted(ServerMessage request, string id) => new()
    {
        CorrelationId = request.CorrelationId,
        Status = ResponseStatus.Ok,
        RunAccepted = new RunAccepted { RunId = id },
    };

    private static CommandResponse Busy(ServerMessage request) => new()
    {
        CorrelationId = request.CorrelationId,
        Status = ResponseStatus.ErrorBusy,
        Message = "A run is in progress.",
    };

    private static JobEvent Event(string operationId, Guid jobId, RunTrigger trigger, JobEventType type) => new()
    {
        RunId = operationId,
        JobId = jobId.ToString(),
        Type = type,
        Trigger = trigger,
        TimestampUnixMs = Now(),
        Summary = type == JobEventType.Succeeded ? new RunSummary { DurationMs = 1500 } : null,
    };

    /// <summary>Sends <paramref name="call"/>, answers the request it makes with <paramref name="answer"/>, and returns both.</summary>
    private static async Task<(ServerMessage Request, HttpResponseMessage Response)> AnsweredAsync(
        Task<HttpResponseMessage> call, FakeAgent agent, ServerMessage.PayloadOneofCase expected, Func<ServerMessage, CommandResponse> answer)
    {
        var next = agent.NextRequestAsync(expected);
        if (await Task.WhenAny(call, next) == call)
        {
            var early = await call;
            early.IsSuccessStatusCode.Should().BeTrue(await early.Content.ReadAsStringAsync(Ct));
        }

        var request = await next;
        await agent.AnswerAsync(answer(request));
        return (request, await call);
    }

    [Fact]
    public async Task AManualCheck_GoesToTheJobsAgent_AndADamagedRepository_ShowsOnTheDashboard()
    {
        await using var setup = await ArrangeAsync(postgres);
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);
        await WatchAsync(setup, "integrityFailed");
        var repositoryId = (await IntegrityListAsync(setup)).Single().GetProperty("repositoryId").GetGuid();
        var checksUrl = $"/api/v1/repositories/{repositoryId}/integrity/checks";

        // No run created the repository yet: nothing to check.
        using (var early = await setup.Admin.PostAsync(checksUrl))
        {
            early.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await CodeOf(early)).Should().Be("repository_not_initialized");
        }

        await InitializeAsync(setup, agent);
        (await IntegrityListAsync(setup)).Single().GetProperty("health").GetString().Should().Be("unknown");

        var (request, response) = await AnsweredAsync(
            setup.Admin.PostAsync(checksUrl), agent, ServerMessage.PayloadOneofCase.CheckRepository, r => Accepted(r, r.CheckRepository.CheckId));

        response.StatusCode.Should().Be(HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync(Ct));
        request.CheckRepository.JobId.Should().Be(setup.JobId.ToString());
        request.CheckRepository.ReadDataPercent.Should().Be(5u, "the default subset");
        var checkId = request.CheckRepository.CheckId;
        (await JsonOf(response)).GetProperty("id").GetString().Should().Be(checkId);

        // One at a time per repository.
        using (var second = await setup.Admin.PostAsync(checksUrl))
        {
            second.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await CodeOf(second)).Should().Be("operation_in_progress");
        }

        // The operation borrows the job's secrets under its own id, without any database password.
        var secrets = await agent.Gateway.GetJobSecretsAsync(new GetJobSecretsRequest { JobId = setup.JobId.ToString(), RunId = checkId }, cancellationToken: Ct);
        secrets.ResticPassword.Should().NotBeEmpty();
        secrets.DatabasePasswords.Should().BeEmpty();

        await agent.SendAsync(new AgentMessage { JobEvent = Event(checkId, setup.JobId, RunTrigger.IntegrityCheck, JobEventType.Started) });
        var damaged = Event(checkId, setup.JobId, RunTrigger.IntegrityCheck, JobEventType.Succeeded);
        damaged.Integrity = new IntegrityResult { Damaged = true, ErrorCount = 2, BrokenPacks = { Pack, "not-a-pack" }, Errors = { "pack abab: not found" }, ReadDataPercent = 5 };
        await agent.SendAsync(new AgentMessage { JobEvent = damaged });
        await EventuallyAsync(async () => (await IntegrityListAsync(setup)).Single().GetProperty("health").GetString() == "damaged");

        var integrity = (await IntegrityListAsync(setup)).Single();
        var check = integrity.GetProperty("checks").EnumerateArray().Single();
        check.GetProperty("status").GetString().Should().Be("Succeeded");
        check.GetProperty("damaged").GetBoolean().Should().BeTrue();
        check.GetProperty("errorCount").GetInt32().Should().Be(2);
        check.GetProperty("brokenPacks").EnumerateArray().Select(p => p.GetString()).Should().Equal(Pack);
        check.GetProperty("trigger").GetString().Should().Be("Manual");

        var dashboard = await JsonOf(await setup.Admin.GetAsync("/api/v1/dashboard"));
        dashboard.GetProperty("health").GetProperty("integrity").GetProperty("damaged").GetInt32().Should().Be(1);
        dashboard.GetProperty("attention").EnumerateArray()
            .Should().Contain(a => a.GetProperty("kind").GetString() == "repositoryDamaged" && a.GetProperty("severity").GetString() == "danger");

        (await AuditAsync(setup.Factory, AuditAction.IntegrityCheckRequested)).Should().ContainSingle(e => e.Success);
        var finished = (await AuditAsync(setup.Factory, AuditAction.IntegrityCheckFinished)).Should().ContainSingle().Subject;
        finished.Success.Should().BeFalse("a damaged repository is a failure to look at");
        finished.GetDetails()["damaged"].Should().Be("true");
        await EventuallyAsync(async () => (await NotifiedAsync(setup)).SequenceEqual(["integrityFailed"]));
        setup.Factory.Logs.AllMessages.Should().NotContain(m => m.Contains(secrets.ResticPassword, StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheSettings_AreValidated_AndAFullMonthlyCheck_ReadsAllTheData()
    {
        await using var setup = await ArrangeAsync(postgres);
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);
        await InitializeAsync(setup, agent);
        var repositoryId = (await IntegrityListAsync(setup)).Single().GetProperty("repositoryId").GetGuid();
        var url = $"/api/v1/repositories/{repositoryId}/integrity";

        using (var invalid = await setup.Admin.SendAsync(HttpMethod.Put, url, new { enabled = true, intervalDays = 0, subsetPercent = 101, fullMonthly = false }))
        {
            invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            var body = await invalid.Content.ReadAsStringAsync(Ct);
            body.Should().Contain("intervalDays").And.Contain("subsetPercent");
        }

        using (var partial = await setup.Admin.SendAsync(HttpMethod.Put, url, new { enabled = true }))
        {
            partial.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        using (var saved = await setup.Admin.SendAsync(HttpMethod.Put, url, new { enabled = true, intervalDays = 14, subsetPercent = 10, fullMonthly = true }))
        {
            saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync(Ct));
        }

        var settings = (await JsonOf(await setup.Admin.GetAsync(url))).GetProperty("settings");
        settings.GetProperty("intervalDays").GetInt32().Should().Be(14);
        settings.GetProperty("fullMonthly").GetBoolean().Should().BeTrue();
        (await AuditAsync(setup.Factory, AuditAction.IntegritySettingsChanged)).Should().ContainSingle();

        var (request, _) = await AnsweredAsync(
            setup.Admin.PostAsync($"{url}/checks"), agent, ServerMessage.PayloadOneofCase.CheckRepository, r => Accepted(r, r.CheckRepository.CheckId));
        request.CheckRepository.ReadDataPercent.Should().Be(100u, "no full check succeeded this month yet");
    }

    [Fact]
    public async Task TheMaintenancePass_StartsWhatIsDue_AndDropsWhatABusyAgentDidNotTake()
    {
        await using var setup = await ArrangeAsync(postgres);
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);
        await InitializeAsync(setup, agent);
        var scheduler = setup.Factory.Services.GetRequiredService<MaintenanceScheduler>();

        var pass = scheduler.RunAsync(Ct);
        var check = await agent.NextRequestAsync(ServerMessage.PayloadOneofCase.CheckRepository);
        await agent.AnswerAsync(Busy(check));
        var test = await agent.NextRequestAsync(ServerMessage.PayloadOneofCase.VerifyRestore);
        test.VerifyRestore.SampleSize.Should().Be(10u, "the default sample");
        await agent.AnswerAsync(Accepted(test, test.VerifyRestore.TestId));
        (await pass).Should().Be(1);

        (await IntegrityListAsync(setup)).Single().GetProperty("checks").EnumerateArray().Should().BeEmpty("a check the agent did not take is tried again later");
        var tests = await JsonOf(await setup.Admin.GetAsync($"/api/v1/jobs/{setup.JobId}/restore-tests"));
        var pending = tests.GetProperty("tests").EnumerateArray().Single();
        pending.GetProperty("status").GetString().Should().Be("Pending");
        pending.GetProperty("trigger").GetString().Should().Be("Scheduled");

        // The test is running: the next pass starts nothing more of it; the check is due again.
        var again = scheduler.RunAsync(Ct);
        var retried = await agent.NextRequestAsync(ServerMessage.PayloadOneofCase.CheckRepository);
        await agent.AnswerAsync(Busy(retried));
        (await again).Should().Be(0);
        await agent.ShouldHaveReceivedNothingAsync("a restore test is already waiting");
    }

    [Fact]
    public async Task ARestoreTest_KeepsItsReport_AndAFailedOne_AsksForAttention()
    {
        await using var setup = await ArrangeAsync(postgres);
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);
        await InitializeAsync(setup, agent);
        await WatchAsync(setup, "restoreTestFailed");
        var url = $"/api/v1/jobs/{setup.JobId}/restore-tests";

        using (var saved = await setup.Admin.SendAsync(HttpMethod.Put, $"{url}/settings", new { enabled = true, intervalDays = 30, sampleSize = 3 }))
        {
            saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync(Ct));
        }

        var (request, response) = await AnsweredAsync(
            setup.Admin.PostAsync(url), agent, ServerMessage.PayloadOneofCase.VerifyRestore, r => Accepted(r, r.VerifyRestore.TestId));
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        request.VerifyRestore.SampleSize.Should().Be(3u);
        var testId = request.VerifyRestore.TestId;

        var passed = Event(testId, setup.JobId, RunTrigger.RestoreTest, JobEventType.Succeeded);
        passed.RestoreTest = new RestoreTestReport
        {
            SnapshotId = OldId,
            CandidateFiles = 42,
            Files =
            {
                new Contracts.V1.RestoreTestFile { SnapshotId = OldId, Path = "/srv/docs/a.txt", Size = 12, Result = RestoreTestResult.Identical },
                new Contracts.V1.RestoreTestFile { SnapshotId = OldId, Path = "/srv/docs/b.txt", Size = 34, Result = RestoreTestResult.Verified },
            },
        };
        await agent.SendAsync(new AgentMessage { JobEvent = passed });
        await EventuallyAsync(async () => (await JsonOf(await setup.Admin.GetAsync(url))).GetProperty("tests")[0].GetProperty("status").GetString() == "Succeeded");
        var test = (await JsonOf(await setup.Admin.GetAsync(url))).GetProperty("tests")[0];
        test.GetProperty("passed").GetBoolean().Should().BeTrue();
        test.GetProperty("candidateFiles").GetInt64().Should().Be(42);

        using (var report = await setup.Admin.GetAsync($"/api/v1/restore-tests/{testId}/report"))
        {
            report.StatusCode.Should().Be(HttpStatusCode.OK);
            report.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
            report.Content.Headers.ContentDisposition!.FileName.Should().Contain(testId);
            var body = await report.Content.ReadAsStringAsync(Ct);
            body.Should().Contain("/srv/docs/a.txt").And.Contain("Identical");
        }

        // A second test finds a file that differs from its unchanged source.
        var (second, _) = await AnsweredAsync(
            setup.Admin.PostAsync(url), agent, ServerMessage.PayloadOneofCase.VerifyRestore, r => Accepted(r, r.VerifyRestore.TestId));
        var failed = Event(second.VerifyRestore.TestId, setup.JobId, RunTrigger.RestoreTest, JobEventType.Succeeded);
        failed.RestoreTest = new RestoreTestReport
        {
            SnapshotId = OldId,
            CandidateFiles = 42,
            Files = { new Contracts.V1.RestoreTestFile { SnapshotId = OldId, Path = "/srv/docs/a.txt", Size = 12, Result = RestoreTestResult.Different } },
        };
        await agent.SendAsync(new AgentMessage { JobEvent = failed });
        await EventuallyAsync(async () => (await JsonOf(await setup.Admin.GetAsync(url))).GetProperty("tests")[0].GetProperty("status").GetString() == "Succeeded");
        (await JsonOf(await setup.Admin.GetAsync(url))).GetProperty("tests")[0].GetProperty("passed").GetBoolean().Should().BeFalse();

        var dashboard = await JsonOf(await setup.Admin.GetAsync("/api/v1/dashboard"));
        dashboard.GetProperty("attention").EnumerateArray()
            .Should().Contain(a => a.GetProperty("kind").GetString() == "restoreTestFailed" && a.GetProperty("jobId").GetGuid() == setup.JobId);
        (await AuditAsync(setup.Factory, AuditAction.RestoreTestFinished)).Select(e => e.Success).Should().Equal(true, false);
        await EventuallyAsync(async () => (await NotifiedAsync(setup)).SequenceEqual(["restoreTestFailed"]));
    }

    [Fact]
    public async Task ADeletion_AsksForTheCode_RefusesYoungOrForeignSnapshots_AndWaitsItsGracePeriod()
    {
        await using var setup = await ArrangeAsync(postgres);
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);
        await WatchAsync(setup, "deletionRequested");
        var url = $"/api/v1/jobs/{setup.JobId}/deletion-requests";
        var key = setup.User.AuthenticatorKey!;

        using (var noCode = await setup.Admin.PostAsync(url, new { snapshotIds = new[] { OldId } }))
        {
            noCode.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await noCode.Content.ReadAsStringAsync(Ct)).Should().Contain("code");
        }

        using (var wrong = await setup.Admin.PostAsync(url, new { snapshotIds = Old, code = Totp.WrongCode(key) }))
        {
            wrong.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await CodeOf(wrong)).Should().Be("invalid_code");
        }

        using (var shortId = await setup.Admin.PostAsync(url, new { snapshotIds = ShortId, code = Totp.Code(key) }))
        {
            shortId.StatusCode.Should().Be(HttpStatusCode.BadRequest, "a deletion names full ids");
        }

        CommandResponse Listing(ServerMessage request) => new()
        {
            CorrelationId = request.CorrelationId,
            Status = ResponseStatus.Ok,
            Snapshots = new SnapshotList
            {
                Snapshots =
                {
                    new SnapshotInfo { Id = YoungId, TimeUnixMs = DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeMilliseconds(), Hostname = "srv" },
                    new SnapshotInfo { Id = OldId, TimeUnixMs = DateTimeOffset.UtcNow.AddDays(-30).ToUnixTimeMilliseconds(), Hostname = "srv" },
                },
            },
        };

        var (_, young) = await AnsweredAsync(
            setup.Admin.PostAsync(url, new { snapshotIds = OldAndYoung, code = Totp.Code(key) }), agent, ServerMessage.PayloadOneofCase.ListSnapshots, Listing);
        young.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await CodeOf(young)).Should().Be("snapshot_too_recent");

        var (_, unknown) = await AnsweredAsync(
            setup.Admin.PostAsync(url, new { snapshotIds = Unknown, code = Totp.Code(key) }), agent, ServerMessage.PayloadOneofCase.ListSnapshots, Listing);
        (await CodeOf(unknown)).Should().Be("snapshot_unknown");

        // Scheduled, then cancelled within the grace period: nothing reaches the agent.
        var (listed, first) = await AnsweredAsync(
            setup.Admin.PostAsync(url, new { snapshotIds = Old, code = Totp.Code(key) }), agent, ServerMessage.PayloadOneofCase.ListSnapshots, Listing);
        listed.ListSnapshots.JobId.Should().Be(setup.JobId.ToString());
        first.StatusCode.Should().Be(HttpStatusCode.Accepted, await first.Content.ReadAsStringAsync(Ct));
        var cancelled = await JsonOf(first);
        cancelled.GetProperty("status").GetString().Should().Be("Scheduled");
        cancelled.GetProperty("effectiveAt").GetDateTimeOffset().Should().BeCloseTo(DateTimeOffset.UtcNow.AddHours(24), TimeSpan.FromMinutes(1));
        var scheduler = setup.Factory.Services.GetRequiredService<MaintenanceScheduler>();
        (await scheduler.RunAsync(Ct)).Should().Be(0, "the grace period is not over");
        using (var cancel = await setup.Admin.PostAsync($"/api/v1/deletion-requests/{cancelled.GetProperty("id").GetString()}/cancel"))
        {
            cancel.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // Scheduled again; its grace period ends: the pass sends it, with the tenant's minimum age.
        var (_, second) = await AnsweredAsync(
            setup.Admin.PostAsync(url, new { snapshotIds = Old, code = Totp.Code(key) }), agent, ServerMessage.PayloadOneofCase.ListSnapshots, Listing);
        var deletionId = (await JsonOf(second)).GetProperty("id").GetGuid();
        await using (var scope = TestTenants.Scope(setup.Factory))
        {
            await scope.ServiceProvider.GetRequiredService<BackupHubDbContext>().DeletionRequests
                .Where(d => d.Id == deletionId).ExecuteUpdateAsync(s => s.SetProperty(d => d.EffectiveAt, DateTimeOffset.UtcNow.AddMinutes(-1)), Ct);
        }

        var pass = scheduler.RunAsync(Ct);
        var forget = await agent.NextRequestAsync(ServerMessage.PayloadOneofCase.ForgetSnapshots);
        forget.ForgetSnapshots.DeletionId.Should().Be(deletionId.ToString());
        forget.ForgetSnapshots.SnapshotIds.Should().Equal(OldId);
        forget.ForgetSnapshots.MinimumAgeDays.Should().Be(7u);
        await agent.AnswerAsync(Accepted(forget, forget.ForgetSnapshots.DeletionId));
        (await pass).Should().BeGreaterThanOrEqualTo(1);

        using (var late = await setup.Admin.PostAsync($"/api/v1/deletion-requests/{deletionId}/cancel"))
        {
            late.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await CodeOf(late)).Should().Be("not_cancellable");
        }

        await agent.SendAsync(new AgentMessage { JobEvent = Event(deletionId.ToString(), setup.JobId, RunTrigger.SnapshotDeletion, JobEventType.Succeeded) });
        await EventuallyAsync(async () =>
            (await JsonOf(await setup.Admin.GetAsync(url))).EnumerateArray().Any(d => d.GetProperty("id").GetGuid() == deletionId && d.GetProperty("status").GetString() == "Succeeded"));

        var requested = await AuditAsync(setup.Factory, AuditAction.SnapshotDeletionRequested);
        requested.Count(e => e.Success).Should().Be(2);
        requested.Should().Contain(e => !e.Success && e.GetDetails()["reason"] == "invalid_code");
        requested.Should().Contain(e => !e.Success && e.GetDetails().GetValueOrDefault("result") == "SnapshotTooRecent");
        (await AuditAsync(setup.Factory, AuditAction.SnapshotDeletionCancelled)).Should().ContainSingle(e => e.Success);
        (await AuditAsync(setup.Factory, AuditAction.SnapshotDeletionSent)).Should().ContainSingle(e => e.Success);
        (await AuditAsync(setup.Factory, AuditAction.SnapshotDeletionFinished)).Should().ContainSingle(e => e.Success);
        // Two requests of one job within the default minimal delay: one notification.
        (await NotifiedAsync(setup)).Should().Equal("deletionRequested");
    }

    [Fact]
    public async Task TheProtection_AsksForTheCode_AndItsMinimumAge_ReachesEveryRetention()
    {
        await using var setup = await ArrangeAsync(postgres);
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);
        var first = await agent.NextRequestAsync(ServerMessage.PayloadOneofCase.SyncSchedule);
        first.SyncSchedule.Jobs.Single().Retention.KeepWithinDays.Should().Be(7u, "the default minimum age");
        await agent.AcknowledgeAsync(first);
        const string url = "/api/v1/settings/protection";

        var defaults = await JsonOf(await setup.Admin.GetAsync(url));
        defaults.GetProperty("effectiveMinimumRetentionDays").GetInt32().Should().Be(7);
        defaults.GetProperty("effectiveDeletionGraceHours").GetInt32().Should().Be(24);

        using (var noCode = await setup.Admin.SendAsync(HttpMethod.Put, url, new { minimumRetentionDays = 3 }))
        {
            noCode.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        using (var invalid = await setup.Admin.SendAsync(HttpMethod.Put, url, new { minimumRetentionDays = 0, deletionGraceHours = 721, code = Totp.Code(setup.User.AuthenticatorKey!) }))
        {
            invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await invalid.Content.ReadAsStringAsync(Ct)).Should().Contain("minimumRetentionDays").And.Contain("deletionGraceHours");
        }

        using (var saved = await setup.Admin.SendAsync(HttpMethod.Put, url, new { minimumRetentionDays = 3, deletionGraceHours = 48, code = Totp.Code(setup.User.AuthenticatorKey!) }))
        {
            saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync(Ct));
            (await JsonOf(saved)).GetProperty("effectiveMinimumRetentionDays").GetInt32().Should().Be(3);
        }

        var schedule = await agent.NextRequestAsync(ServerMessage.PayloadOneofCase.SyncSchedule);
        schedule.SyncSchedule.Jobs.Single().Retention.KeepWithinDays.Should().Be(3u);
        schedule.SyncSchedule.Revision.Should().NotBe(first.SyncSchedule.Revision);
        await agent.AcknowledgeAsync(schedule);

        var (run, _) = await AnsweredAsync(
            setup.Admin.PostAsync($"/api/v1/jobs/{setup.JobId}/run"), agent, ServerMessage.PayloadOneofCase.RunJobNow,
            r => Accepted(r, Guid.CreateVersion7().ToString()));
        run.RunJobNow.Job.Retention.KeepWithinDays.Should().Be(3u);

        var changes = await AuditAsync(setup.Factory, AuditAction.ProtectionSettingsChanged);
        changes.Should().ContainSingle(e => e.Success).Which.GetDetails()["unlock"].Should().Be("true", "3 days is below the default");
        setup.Factory.Logs.AllMessages.Should().Contain(m => m.Contains("lowered below its defaults", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnOperation_WithoutNews_IsLost_AndComesBackWithTheHeartbeat()
    {
        await using var setup = await ArrangeAsync(postgres);
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);
        await InitializeAsync(setup, agent);
        var url = $"/api/v1/jobs/{setup.JobId}/restore-tests";
        var (request, _) = await AnsweredAsync(
            setup.Admin.PostAsync(url), agent, ServerMessage.PayloadOneofCase.VerifyRestore, r => Accepted(r, r.VerifyRestore.TestId));
        var testId = Guid.Parse(request.VerifyRestore.TestId);
        await using (var scope = TestTenants.Scope(setup.Factory))
        {
            await scope.ServiceProvider.GetRequiredService<BackupHubDbContext>().RestoreTests
                .Where(t => t.Id == testId).ExecuteUpdateAsync(s => s.SetProperty(t => t.LastSeenAt, DateTimeOffset.UtcNow.AddMinutes(-11)), Ct);
        }

        (await setup.Factory.Services.GetRequiredService<LostRunSweeper>().SweepAsync(Ct)).Should().Be(1);
        (await JsonOf(await setup.Admin.GetAsync(url))).GetProperty("tests")[0].GetProperty("status").GetString().Should().Be("Lost");

        await agent.SendAsync(new AgentMessage { Heartbeat = new Heartbeat { TimestampUnixMs = Now(), RunningRunId = testId.ToString() } });
        await EventuallyAsync(async () => (await JsonOf(await setup.Admin.GetAsync(url))).GetProperty("tests")[0].GetProperty("status").GetString() == "Running");
    }

    [Fact]
    public async Task AnotherTenantsRepositoryJobOrOperation_IsNotFound()
    {
        await using var setup = await ArrangeAsync(postgres);
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);
        await InitializeAsync(setup, agent);
        var repositoryId = (await IntegrityListAsync(setup)).Single().GetProperty("repositoryId").GetGuid();
        var (request, _) = await AnsweredAsync(
            setup.Admin.PostAsync($"/api/v1/jobs/{setup.JobId}/restore-tests"), agent, ServerMessage.PayloadOneofCase.VerifyRestore, r => Accepted(r, r.VerifyRestore.TestId));

        var other = await TestTenants.CreateAsync(setup.Factory, "Autre");
        var (stranger, _) = await SignedInAsync(setup.Factory, tenantId: other);
        using (stranger)
        {
            (await stranger.GetAsync($"/api/v1/repositories/{repositoryId}/integrity")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await stranger.PostAsync($"/api/v1/repositories/{repositoryId}/integrity/checks")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await stranger.GetAsync($"/api/v1/jobs/{setup.JobId}/restore-tests")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await stranger.GetAsync($"/api/v1/restore-tests/{request.VerifyRestore.TestId}/report")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await stranger.PostAsync($"/api/v1/maintenance/{request.VerifyRestore.TestId}/cancel")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await stranger.GetAsync($"/api/v1/jobs/{setup.JobId}/deletion-requests")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await JsonOf(await stranger.GetAsync("/api/v1/repositories/integrity"))).EnumerateArray().Should().BeEmpty();
            (await JsonOf(await stranger.GetAsync("/api/v1/settings/protection"))).GetProperty("effectiveMinimumRetentionDays").GetInt32().Should().Be(7);
        }
    }

    [Fact]
    public void TheDefaultPass_RunsEveryFiveMinutes_AndTheDefaultMinimumAge_KeepsTheKnownRevisions()
    {
        new MaintenanceOptions().PassInterval.Should().Be(TimeSpan.FromMinutes(5));
        (Guid, int)[] jobs = [(Guid.Parse("00000000-0000-0000-0000-000000000001"), 3)];

        // An agent upgraded with its server announces the revision it had: unchanged while the minimum is the default.
        JobMapping.ScheduleRevision(jobs, null, ProtectionSettings.DefaultMinimumRetentionDays).Should().Be(JobMapping.ScheduleRevision(jobs));
        JobMapping.ScheduleRevision(jobs, null, 3).Should().NotBe(JobMapping.ScheduleRevision(jobs));
    }
}
