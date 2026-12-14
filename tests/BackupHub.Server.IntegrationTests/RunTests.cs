using System.Net;
using BackupHub.Application.Jobs;
using BackupHub.Contracts.V1;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Jobs;
using BackupHub.Domain.Security;
using BackupHub.Infrastructure.Jobs;
using BackupHub.Infrastructure.Persistence;
using BackupHub.Server.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static BackupHub.Server.IntegrationTests.Infrastructure.JobTestKit;
using ProtoSummary = BackupHub.Contracts.V1.RunSummary;
using ProtoTrigger = BackupHub.Contracts.V1.RunTrigger;

namespace BackupHub.Server.IntegrationTests;

/// <summary>
/// Phase 04, sub-step 04d-1: manual runs sent by the server (<c>RunJobNow</c>, <c>CancelRun</c>), the runs recorded
/// idempotently from the agent's events (key <c>run_id</c> + type), only for the jobs of the agent named by the
/// certificate (S3, S19), and lost when no news comes for <c>BackupHub:Runs:LostAfter</c>.
/// </summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class RunTests(PostgresFixture postgres)
{
    private static readonly string SnapshotId = new('c', 64);
    private static readonly object[] DocsSource = Paths("/srv/docs");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record Setup(ServerFactory Factory, ApiClient Admin, EnrolledTestAgent Agent, Guid JobId, string Password) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Admin.Dispose();
            Agent.Dispose();
            await Factory.DisposeAsync();
        }
    }

    private static async Task<Setup> SetupAsync(PostgresFixture postgres)
    {
        var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        var agent = await AgentAsync(factory);
        var destination = await DestinationAsync(admin);
        var created = await JobAsync(admin, agent.AgentId, destination);
        return new Setup(
            factory,
            admin,
            agent,
            created.GetProperty("job").GetProperty("id").GetGuid(),
            created.GetProperty("repository").GetProperty("password").GetString()!);
    }

    private static string RunUrl(Guid jobId) => $"/api/v1/jobs/{jobId}/run";

    private static string CancelUrl(Guid runId) => $"/api/v1/runs/{runId}/cancel";

    private static CommandResponse Accepted(ServerMessage request, Guid runId) => new()
    {
        CorrelationId = request.CorrelationId,
        Status = ResponseStatus.Ok,
        RunAccepted = new RunAccepted { RunId = runId.ToString() },
    };

    private static JobEvent Event(Guid runId, Guid jobId, JobEventType type, DateTimeOffset? at = null) => new()
    {
        RunId = runId.ToString(),
        JobId = jobId.ToString(),
        Type = type,
        Trigger = ProtoTrigger.Manual,
        TimestampUnixMs = (at ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds(),
    };

    private static JobEvent Succeeded(Guid runId, Guid jobId)
    {
        var succeeded = Event(runId, jobId, JobEventType.Succeeded);
        succeeded.Summary = new ProtoSummary
        {
            SnapshotId = SnapshotId,
            FilesNew = 4,
            FilesChanged = 1,
            FilesUnmodified = 20,
            DataAddedBytes = 2048,
            TotalFilesProcessed = 25,
            TotalBytesProcessed = 100_000,
            DurationMs = 3_000,
            RepositoryInitialized = true,
        };
        return succeeded;
    }

    private static async Task<JobRun?> RunAsync(ServerFactory factory, Guid runId, Guid? tenantId = null)
    {
        await using var scope = TestTenants.Scope(factory, tenantId);
        return await scope.ServiceProvider.GetRequiredService<BackupHubDbContext>().JobRuns.AsNoTracking().SingleOrDefaultAsync(r => r.Id == runId, Ct);
    }

    private static async Task<int> RunCountAsync(ServerFactory factory)
    {
        await using var scope = TestTenants.Scope(factory);
        return await scope.ServiceProvider.GetRequiredService<BackupHubDbContext>().JobRuns.CountAsync(Ct);
    }

    private static async Task EventuallyAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!await condition())
        {
            DateTime.UtcNow.Should().BeBefore(deadline, "the condition should be met within 10 s");
            await Task.Delay(50, Ct);
        }
    }

    /// <summary>A heartbeat after the messages: once its effect shows, the stream read every message before it.</summary>
    private static async Task FlushAsync(ServerFactory factory, FakeAgent agent, Guid agentId, Guid? tenantId = null)
    {
        var old = DateTimeOffset.UtcNow.AddHours(-1);
        await using (var scope = TestTenants.Scope(factory, tenantId))
        {
            await scope.ServiceProvider.GetRequiredService<BackupHubDbContext>().Agents
                .Where(a => a.Id == agentId).ExecuteUpdateAsync(s => s.SetProperty(a => a.LastSeenAt, old), Ct);
        }

        await agent.SendAsync(new AgentMessage { Heartbeat = new Heartbeat { TimestampUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() } });
        await EventuallyAsync(async () =>
        {
            await using var scope = TestTenants.Scope(factory, tenantId);
            var agent = await scope.ServiceProvider.GetRequiredService<BackupHubDbContext>().Agents.AsNoTracking().SingleAsync(a => a.Id == agentId, Ct);
            return agent.LastSeenAt > old.AddMinutes(30);
        });
    }

    private static async Task SetLastSeenAsync(ServerFactory factory, Guid runId, DateTimeOffset lastSeen)
    {
        await using var scope = TestTenants.Scope(factory);
        await scope.ServiceProvider.GetRequiredService<BackupHubDbContext>().JobRuns
            .Where(r => r.Id == runId).ExecuteUpdateAsync(s => s.SetProperty(r => r.LastSeenAt, lastSeen), Ct);
    }

    [Fact]
    public async Task RunAndCancel_AreForAdministrators()
    {
        await using var factory = await StartAsync(postgres);
        var (viewer, _) = await SignedInAsync(factory, Roles.Viewer);
        using var _viewer = viewer;

        (await viewer.PostAsync(RunUrl(Guid.NewGuid()))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await viewer.PostAsync(CancelUrl(Guid.NewGuid()))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Run_SendsTheJobDefinitionWithoutSecret_AndRecordsTheAcceptedRun()
    {
        await using var setup = await SetupAsync(postgres);
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);
        var runId = Guid.CreateVersion7();

        var call = setup.Admin.PostAsync(RunUrl(setup.JobId));
        var request = await agent.NextRequestAsync(ServerMessage.PayloadOneofCase.RunJobNow);
        await agent.AnswerAsync(Accepted(request, runId));
        using var response = await call;

        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        response.Headers.Location!.ToString().Should().Be($"/api/v1/runs/{runId}");
        (await JsonOf(response)).GetProperty("runId").GetGuid().Should().Be(runId);

        var job = request.RunJobNow.Job;
        job.JobId.Should().Be(setup.JobId.ToString());
        job.Name.Should().Be("Documents");
        job.Enabled.Should().BeTrue();
        job.Sources.Select(s => s.Path.Path).Should().Equal("/srv/docs");
        job.Excludes.Should().BeEmpty();
        request.ToString().Should().NotContain(setup.Password).And.NotContain(RefreshToken).And.NotContain(ClientSecret);

        var run = await RunAsync(setup.Factory, runId);
        run.Should().NotBeNull();
        run!.Status.Should().Be(RunStatus.Running);
        run.Trigger.Should().Be(Domain.Jobs.RunTrigger.Manual);
        run.JobId.Should().Be(setup.JobId);
        run.AgentId.Should().Be(setup.Agent.AgentId);

        var audit = (await AuditAsync(setup.Factory, AuditAction.RunStarted)).Single();
        audit.Success.Should().BeTrue();
        audit.AgentId.Should().Be(setup.Agent.AgentId);
        audit.GetDetails()["runId"].Should().Be(runId.ToString());
        audit.GetDetails()["jobId"].Should().Be(setup.JobId.ToString());
    }

    [Fact]
    public async Task Run_RefusesAnUnknownForeignOrDisabledJob_WithoutReachingTheAgent()
    {
        await using var setup = await SetupAsync(postgres);
        var otherTenant = await TestTenants.CreateAsync(setup.Factory, "autre");
        var (foreignAdmin, _) = await SignedInAsync(setup.Factory, tenantId: otherTenant);
        using var _foreign = foreignAdmin;
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);

        (await setup.Admin.PostAsync(RunUrl(Guid.NewGuid()))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await foreignAdmin.PostAsync(RunUrl(setup.JobId))).StatusCode.Should().Be(HttpStatusCode.NotFound);

        using (var disable = await setup.Admin.SendAsync(HttpMethod.Put, $"/api/v1/jobs/{setup.JobId}", new { name = "Documents", enabled = false, sources = DocsSource, excludes = Array.Empty<string>() }))
        {
            disable.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using (var disabled = await setup.Admin.PostAsync(RunUrl(setup.JobId)))
        {
            disabled.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await CodeOf(disabled)).Should().Be("job_disabled");
        }

        (await AuditAsync(setup.Factory, AuditAction.RunStarted)).Should().BeEmpty();
        (await RunCountAsync(setup.Factory)).Should().Be(0);
        await agent.ShouldHaveReceivedNothingAsync("nothing could run");
    }

    [Fact]
    public async Task Run_MapsTheAgentRefusals()
    {
        await using var setup = await SetupAsync(postgres);

        using (var offline = await setup.Admin.PostAsync(RunUrl(setup.JobId)))
        {
            offline.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await CodeOf(offline)).Should().Be("agent_offline");
        }

        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);
        foreach (var (answer, status, code) in new (Func<ServerMessage, CommandResponse>, HttpStatusCode, string)[]
        {
            (r => new CommandResponse { CorrelationId = r.CorrelationId, Status = ResponseStatus.ErrorBusy, Message = "A run is in progress." }, HttpStatusCode.Conflict, "run_in_progress"),
            (r => new CommandResponse { CorrelationId = r.CorrelationId, Status = ResponseStatus.ErrorDisabled }, HttpStatusCode.Conflict, "job_disabled"),
            (r => new CommandResponse { CorrelationId = r.CorrelationId, Status = ResponseStatus.ErrorInvalid, Message = "Invalid job." }, HttpStatusCode.BadGateway, "agent_error"),
            (r => new CommandResponse { CorrelationId = r.CorrelationId, Status = ResponseStatus.Ok, RunAccepted = new RunAccepted { RunId = "not-a-run" } }, HttpStatusCode.BadGateway, "agent_error"),
            (r => new CommandResponse { CorrelationId = r.CorrelationId, Status = ResponseStatus.Ok, Ack = new Ack() }, HttpStatusCode.BadGateway, "agent_error"),
            (r => new CommandResponse { CorrelationId = r.CorrelationId, Status = ResponseStatus.ErrorBusy, RunAccepted = new RunAccepted { RunId = Guid.NewGuid().ToString() } }, HttpStatusCode.BadGateway, "agent_error"),
        })
        {
            var call = setup.Admin.PostAsync(RunUrl(setup.JobId));
            var request = await agent.NextRequestAsync(ServerMessage.PayloadOneofCase.RunJobNow);
            await agent.AnswerAsync(answer(request));
            using var response = await call;
            response.StatusCode.Should().Be(status);
            (await CodeOf(response)).Should().Be(code);
        }

        // The offline attempt never reached a stream: not audited.
        var audit = await AuditAsync(setup.Factory, AuditAction.RunStarted);
        audit.Should().HaveCount(6).And.OnlyContain(e => !e.Success);
        audit[0].GetDetails()["result"].Should().Be("Busy");
        audit.Should().OnlyContain(e => !e.GetDetails().ContainsKey("runId"));
        (await RunCountAsync(setup.Factory)).Should().Be(0);
    }

    [Fact]
    public async Task Cancel_SendsCancelRun_ForARunningRunOnly()
    {
        await using var setup = await SetupAsync(postgres);
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);
        var runId = Guid.CreateVersion7();
        var start = setup.Admin.PostAsync(RunUrl(setup.JobId));
        await agent.AnswerAsync(Accepted(await agent.NextRequestAsync(ServerMessage.PayloadOneofCase.RunJobNow), runId));
        (await start).StatusCode.Should().Be(HttpStatusCode.Accepted);

        (await setup.Admin.PostAsync(CancelUrl(Guid.NewGuid()))).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // The agent no longer runs it (ended meanwhile): 409.
        var notFound = setup.Admin.PostAsync(CancelUrl(runId));
        var first = await agent.NextRequestAsync(ServerMessage.PayloadOneofCase.CancelRun);
        first.CancelRun.RunId.Should().Be(runId.ToString());
        await agent.AnswerAsync(new CommandResponse { CorrelationId = first.CorrelationId, Status = ResponseStatus.ErrorNotFound });
        using (var response = await notFound)
        {
            response.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await CodeOf(response)).Should().Be("run_not_running");
        }

        var cancel = setup.Admin.PostAsync(CancelUrl(runId));
        var second = await agent.NextRequestAsync(ServerMessage.PayloadOneofCase.CancelRun);
        await agent.AnswerAsync(new CommandResponse { CorrelationId = second.CorrelationId, Status = ResponseStatus.Ok, Ack = new Ack() });
        (await cancel).StatusCode.Should().Be(HttpStatusCode.Accepted);

        await agent.SendAsync(new AgentMessage { JobEvent = Event(runId, setup.JobId, JobEventType.Cancelled) });
        await EventuallyAsync(async () => (await RunAsync(setup.Factory, runId))!.Status == RunStatus.Cancelled);

        using (var ended = await setup.Admin.PostAsync(CancelUrl(runId)))
        {
            ended.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await CodeOf(ended)).Should().Be("run_not_running");
        }

        var audit = await AuditAsync(setup.Factory, AuditAction.RunCancelRequested);
        audit.Select(e => e.Success).Should().Equal(false, true);
        audit[1].GetDetails()["runId"].Should().Be(runId.ToString());
        await agent.ShouldHaveReceivedNothingAsync("an ended run is not cancelled");
    }

    [Fact]
    public async Task ARunStartedFromTheTray_IsRecordedAsLocalTray_AndAuditedOnce()
    {
        // 09a: the tray client of the machine asks the agent, which starts the run itself (like its scheduler) and tells the
        // server with the LOCAL_TRAY trigger. The audit log is the only trace of who asked: written once, even if replayed.
        await using var setup = await SetupAsync(postgres);
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);
        var runId = Guid.CreateVersion7();
        var started = Event(runId, setup.JobId, JobEventType.Started);
        started.Trigger = ProtoTrigger.LocalTray;
        var succeeded = Succeeded(runId, setup.JobId);
        succeeded.Trigger = ProtoTrigger.LocalTray;

        await agent.SendAsync(new AgentMessage { JobEvent = started });
        await agent.SendAsync(new AgentMessage { JobEvent = started });
        await agent.SendAsync(new AgentMessage { JobEvent = succeeded });
        await FlushAsync(setup.Factory, agent, setup.Agent.AgentId);

        var run = (await RunAsync(setup.Factory, runId))!;
        run.Trigger.Should().Be(Domain.Jobs.RunTrigger.LocalTray);
        run.Status.Should().Be(RunStatus.Succeeded);
        using var response = await setup.Admin.GetAsync($"/api/v1/runs/{runId}");
        (await JsonOf(response)).GetProperty("trigger").GetString().Should().Be("LocalTray");
        var audit = (await AuditAsync(setup.Factory, AuditAction.LocalRunStarted)).Single();
        audit.Success.Should().BeTrue();
        audit.AgentId.Should().Be(setup.Agent.AgentId);
        audit.GetDetails()["runId"].Should().Be(runId.ToString());
        audit.GetDetails()["jobId"].Should().Be(setup.JobId.ToString());
        audit.GetDetails()["trigger"].Should().Be("local_tray");
        (await AuditAsync(setup.Factory, AuditAction.RunStarted)).Should().BeEmpty("no user of the console started it");
    }

    [Fact]
    public async Task ALocalTrayRun_OfAJobThatIsNotTheAgents_IsIgnoredAndNotAudited()
    {
        await using var setup = await SetupAsync(postgres);
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);
        var runId = Guid.CreateVersion7();
        var started = Event(runId, Guid.NewGuid(), JobEventType.Started);
        started.Trigger = ProtoTrigger.LocalTray;

        await agent.SendAsync(new AgentMessage { JobEvent = started });
        await FlushAsync(setup.Factory, agent, setup.Agent.AgentId);

        (await RunAsync(setup.Factory, runId)).Should().BeNull();
        (await AuditAsync(setup.Factory, AuditAction.LocalRunStarted)).Should().BeEmpty();
    }

    [Fact]
    public async Task AScheduledRun_StartedByTheAgentAlone_IsRecordedAsScheduled()
    {
        // 05a-2: no RunJobNow, no RunAccepted: the agent's scheduler starts the run, its events create it.
        await using var setup = await SetupAsync(postgres);
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);
        var runId = Guid.CreateVersion7();
        var started = Event(runId, setup.JobId, JobEventType.Started);
        started.Trigger = ProtoTrigger.Scheduled;
        var succeeded = Succeeded(runId, setup.JobId);
        succeeded.Trigger = ProtoTrigger.Scheduled;

        await agent.SendAsync(new AgentMessage { JobEvent = started });
        await agent.SendAsync(new AgentMessage { JobEvent = succeeded });
        await FlushAsync(setup.Factory, agent, setup.Agent.AgentId);

        var run = (await RunAsync(setup.Factory, runId))!;
        run.Trigger.Should().Be(Domain.Jobs.RunTrigger.Scheduled);
        run.Status.Should().Be(RunStatus.Succeeded);
        using var response = await setup.Admin.GetAsync($"/api/v1/runs/{runId}");
        (await JsonOf(response)).GetProperty("trigger").GetString().Should().Be("Scheduled");
        (await AuditAsync(setup.Factory, AuditAction.RunStarted)).Should().BeEmpty("no one started it");
    }

    [Fact]
    public async Task Events_AreRecordedOnce_EvenReplayed()
    {
        await using var setup = await SetupAsync(postgres);
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);
        var runId = Guid.CreateVersion7();
        var startedAt = DateTimeOffset.UtcNow.AddSeconds(-5);
        var failed = Event(Guid.CreateVersion7(), setup.JobId, JobEventType.Failed);
        failed.ErrorMessage = "Source /srv/docs is missing.";

        AgentMessage[] messages =
        [
            new() { JobEvent = Event(runId, setup.JobId, JobEventType.Started, startedAt) },
            new() { JobEvent = Event(runId, setup.JobId, JobEventType.Progress) },
            new() { JobEvent = Succeeded(runId, setup.JobId) },
            // Replayed after a reconnection: nothing changes.
            new() { JobEvent = Event(runId, setup.JobId, JobEventType.Started, startedAt) },
            new() { JobEvent = Succeeded(runId, setup.JobId) },
            new() { JobEvent = Event(runId, setup.JobId, JobEventType.Failed) },
            // A run known by its end only (its STARTED was lost).
            new() { JobEvent = failed },
        ];
        foreach (var message in messages)
        {
            await agent.SendAsync(message);
        }

        await FlushAsync(setup.Factory, agent, setup.Agent.AgentId);

        var run = (await RunAsync(setup.Factory, runId))!;
        run.Status.Should().Be(RunStatus.Succeeded);
        run.StartedAt.ToUnixTimeMilliseconds().Should().Be(startedAt.ToUnixTimeMilliseconds());
        run.FinishedAt.Should().NotBeNull();
        run.SnapshotId.Should().Be(SnapshotId);
        run.FilesNew.Should().Be(4);
        run.FilesChanged.Should().Be(1);
        run.FilesUnmodified.Should().Be(20);
        run.DataAddedBytes.Should().Be(2048);
        run.TotalBytesProcessed.Should().Be(100_000);
        run.DurationMs.Should().Be(3_000);
        run.ErrorMessage.Should().BeNull();

        var lostStart = (await RunAsync(setup.Factory, Guid.Parse(failed.RunId)))!;
        lostStart.Status.Should().Be(RunStatus.Failed);
        lostStart.ErrorMessage.Should().Be("Source /srv/docs is missing.");
        (await RunCountAsync(setup.Factory)).Should().Be(2);
        await using (var scope = TestTenants.Scope(setup.Factory))
        {
            // The first run created the repository with restic init: recorded once.
            var repository = await scope.ServiceProvider.GetRequiredService<BackupHubDbContext>().Repositories.AsNoTracking().SingleAsync(Ct);
            repository.InitializedAt.Should().NotBeNull();
            repository.InitializedAt!.Value.Should().BeOnOrBefore(run.FinishedAt!.Value);
        }

        setup.Factory.Logs.AllMessages.Should().NotContain(m => m.Contains("is missing", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Events_OfAnotherAgentsJobOrRun_AreIgnored_AndTheStreamStaysOpen()
    {
        await using var setup = await SetupAsync(postgres);
        using var neighbour = await AgentAsync(setup.Factory, hostname: "neighbour");
        var otherTenant = await TestTenants.CreateAsync(setup.Factory, "autre");
        using var foreign = await AgentAsync(setup.Factory, tenantId: otherTenant, hostname: "foreign");
        await using var owner = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);
        var runId = Guid.CreateVersion7();
        await owner.SendAsync(new AgentMessage { JobEvent = Event(runId, setup.JobId, JobEventType.Started) });
        await FlushAsync(setup.Factory, owner, setup.Agent.AgentId);
        var secondJob = (await JobAsync(setup.Admin, setup.Agent.AgentId, await DestinationOfAsync(setup), "Photos")).GetProperty("job").GetProperty("id").GetGuid();

        await using (var intruder = await FakeAgent.ConnectAsync(setup.Factory, neighbour))
        {
            // Another agent's job, and the run of another agent: refused.
            await intruder.SendAsync(new AgentMessage { JobEvent = Event(Guid.CreateVersion7(), setup.JobId, JobEventType.Started) });
            await intruder.SendAsync(new AgentMessage { JobEvent = Event(runId, setup.JobId, JobEventType.Failed) });
            await FlushAsync(setup.Factory, intruder, neighbour.AgentId);
        }

        await using (var stranger = await FakeAgent.ConnectAsync(setup.Factory, foreign))
        {
            await stranger.SendAsync(new AgentMessage { JobEvent = Event(runId, setup.JobId, JobEventType.Failed) });
            await stranger.SendAsync(new AgentMessage { JobEvent = Event(Guid.CreateVersion7(), setup.JobId, JobEventType.Started) });
            await FlushAsync(setup.Factory, stranger, foreign.AgentId, otherTenant);
        }

        // The owner names its run under another of its jobs: not this run.
        await owner.SendAsync(new AgentMessage { JobEvent = Event(runId, secondJob, JobEventType.Failed) });
        await FlushAsync(setup.Factory, owner, setup.Agent.AgentId);

        (await RunAsync(setup.Factory, runId))!.Status.Should().Be(RunStatus.Running);
        (await RunCountAsync(setup.Factory)).Should().Be(1);
        await using (var scope = TestTenants.Scope(setup.Factory, otherTenant))
        {
            (await scope.ServiceProvider.GetRequiredService<BackupHubDbContext>().JobRuns.CountAsync(Ct)).Should().Be(0);
        }

        setup.Factory.Logs.AllMessages.Count(m => m.Contains("not one of its jobs or runs", StringComparison.Ordinal)).Should().BeGreaterThanOrEqualTo(3);
    }

    [Fact]
    public async Task Runs_WithoutNews_AreLost_AndComeBackWithNews()
    {
        await using var setup = await SetupAsync(postgres);
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);
        var silent = Guid.CreateVersion7();
        var alive = Guid.CreateVersion7();
        var ended = Guid.CreateVersion7();
        await agent.SendAsync(new AgentMessage { JobEvent = Event(silent, setup.JobId, JobEventType.Started) });
        await agent.SendAsync(new AgentMessage { JobEvent = Event(alive, setup.JobId, JobEventType.Started) });
        await agent.SendAsync(new AgentMessage { JobEvent = Event(ended, setup.JobId, JobEventType.Started) });
        await agent.SendAsync(new AgentMessage { JobEvent = Event(ended, setup.JobId, JobEventType.Cancelled) });
        await FlushAsync(setup.Factory, agent, setup.Agent.AgentId);
        var old = DateTimeOffset.UtcNow.AddMinutes(-11);
        await SetLastSeenAsync(setup.Factory, silent, old);
        await SetLastSeenAsync(setup.Factory, alive, DateTimeOffset.UtcNow.AddMinutes(-9));
        await SetLastSeenAsync(setup.Factory, ended, old);

        var sweeper = setup.Factory.Services.GetRequiredService<LostRunSweeper>();
        (await sweeper.SweepAsync(Ct)).Should().Be(1);

        (await RunAsync(setup.Factory, silent))!.Status.Should().Be(RunStatus.Lost);
        (await RunAsync(setup.Factory, alive))!.Status.Should().Be(RunStatus.Running);
        (await RunAsync(setup.Factory, ended))!.Status.Should().Be(RunStatus.Cancelled);

        // The heartbeat names the lost run: it is running after all.
        await agent.SendAsync(new AgentMessage { Heartbeat = new Heartbeat { TimestampUnixMs = 1, RunningRunId = silent.ToString() } });
        await EventuallyAsync(async () => (await RunAsync(setup.Factory, silent))!.Status == RunStatus.Running);
        var revived = (await RunAsync(setup.Factory, silent))!;
        revived.FinishedAt.Should().BeNull();
        revived.LastSeenAt.Should().BeAfter(old.AddMinutes(10));

        // Lost again, then its late end still counts.
        await SetLastSeenAsync(setup.Factory, silent, old);
        (await sweeper.SweepAsync(Ct)).Should().Be(1);
        await agent.SendAsync(new AgentMessage { JobEvent = Succeeded(silent, setup.JobId) });
        await EventuallyAsync(async () => (await RunAsync(setup.Factory, silent))!.Status == RunStatus.Succeeded);
    }

    [Fact]
    public async Task Accepted_ThenStarted_IsOneRun()
    {
        await using var setup = await SetupAsync(postgres);
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);
        var runId = Guid.CreateVersion7();

        // The real agent writes STARTED around its answer: both orders give one run.
        var call = setup.Admin.PostAsync(RunUrl(setup.JobId));
        var request = await agent.NextRequestAsync(ServerMessage.PayloadOneofCase.RunJobNow);
        await agent.SendAsync(new AgentMessage { JobEvent = Event(runId, setup.JobId, JobEventType.Started) });
        await agent.AnswerAsync(Accepted(request, runId));
        (await call).StatusCode.Should().Be(HttpStatusCode.Accepted);
        await FlushAsync(setup.Factory, agent, setup.Agent.AgentId);

        (await RunCountAsync(setup.Factory)).Should().Be(1);
        (await RunAsync(setup.Factory, runId))!.Status.Should().Be(RunStatus.Running);
        await using var scope = TestTenants.Scope(setup.Factory);
        (await scope.ServiceProvider.GetRequiredService<IJobRuns>().GetAsync(runId, Ct))!.JobId.Should().Be(setup.JobId);
    }

    private static async Task<Guid> DestinationOfAsync(Setup setup)
    {
        await using var scope = TestTenants.Scope(setup.Factory);
        return await scope.ServiceProvider.GetRequiredService<BackupHubDbContext>().BackupJobs.Where(j => j.Id == setup.JobId).Select(j => j.DestinationId).SingleAsync(Ct);
    }
}
