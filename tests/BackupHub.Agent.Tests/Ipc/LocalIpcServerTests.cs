// The helpers of these tests carry TestContext.Current.CancellationToken; the Timeout turns a blocked pipe into a failure.
#pragma warning disable xUnit1069
using System.IO.Pipes;
using System.Text;
using BackupHub.Agent.Configuration;
using BackupHub.Agent.Ipc;
using BackupHub.Agent.Jobs;
using BackupHub.Contracts.V1;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BackupHub.Agent.Tests.Ipc;

/// <summary>
/// Phase 09, sub-step 09a: the agent's end of the local pipe, on a real pipe (a socket under Unix, a pipe under
/// Windows) with the identity of the caller given by the test, since reading a token is Windows only.
/// <c>GetStatus</c> for everyone, <c>RunJobNow</c> and <c>CancelRun</c> by <c>tray.allowRunNow</c>, <c>GetLogPath</c> for
/// administrators; the run is reported with the <c>LOCAL_TRAY</c> trigger; nothing can stop the agent.
/// </summary>
public sealed class LocalIpcServerTests : IAsyncDisposable
{
    private static readonly Guid JobId = Guid.Parse("0193c6a4-0000-7000-8000-000000000011");
    private static readonly Guid DisabledJobId = Guid.Parse("0193c6a4-0000-7000-8000-000000000012");

    private readonly string _pipeName = "bh-ipc-" + Guid.NewGuid().ToString("N");
    private readonly ScheduleState _schedule = new();
    private readonly JobLocalState _history = new();
    private readonly JobEventOutbox _outbox = new(NullLogger<JobEventOutbox>.Instance);
    private readonly FakeRuns _runs = new();
    private readonly AgentOptions _options = new();
    private readonly IpcStatusProvider _status;
    private readonly IpcRequestHandler _handler;
    private readonly FakeResolver _resolver = new();
    private LocalIpcServer? _server;
    private int _revision;

    public LocalIpcServerTests()
    {
        Apply(Job(JobId, "Documents"), Job(DisabledJobId, "Archive", enabled: false));
        _status = new IpcStatusProvider(_schedule, _history, _ => null, _outbox, "9.9.9", () => "https://backup.example:8443/");
        _handler = new IpcRequestHandler(
            Options.Create(_options), _schedule, _runs, _runs, new NoSecrets(), _status, NullLogger<IpcRequestHandler>.Instance);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        if (_server is not null)
        {
            await _server.StopAsync(CancellationToken.None);
            _server.Dispose();
        }

        _status.Dispose();
        _outbox.Dispose();
    }

    private static JobDefinition Job(Guid id, string name, bool enabled = true) => new()
    {
        JobId = id.ToString("D"),
        Name = name,
        Enabled = enabled,
        Sources = { new JobSource { Path = new PathSource { Path = "/data" } } },
    };

    private void Apply(params JobDefinition[] jobs)
    {
        var schedule = new SyncSchedule { Revision = (++_revision).ToString("x32", System.Globalization.CultureInfo.InvariantCulture) };
        schedule.Jobs.Add(jobs);
        _schedule.TryApply(schedule, out var error).Should().BeTrue(error);
    }

    private async Task StartAsync(CallerLevel level = CallerLevel.User, TrayRunPolicy allowRunNow = TrayRunPolicy.Admins)
    {
        _resolver.Identity = new CallerIdentity(level, "tester");
        _options.Tray.AllowRunNow = allowRunNow;
        _server = new LocalIpcServer(new TestPipeFactory(_pipeName), _resolver, _handler, _status, NullLogger<LocalIpcServer>.Instance);
        await _server.StartAsync(Ct);
    }

    private async Task<Client> ConnectAsync()
    {
        var client = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync(10_000, Ct);
        return new Client(client);
    }

    private async Task<IpcResponse> CallAsync(string type, string? jobId = null)
    {
        await using var client = await ConnectAsync();
        await client.SendAsync(new IpcRequest(IpcProtocol.Version, type, jobId));
        return await client.ReceiveAsync();
    }

    [Fact(Timeout = 60_000)]
    public async Task GetStatus_ShowsTheJobsOfTheMachine_ToAStandardUser()
    {
        await StartAsync(CallerLevel.User);
        _history.Track([JobId], DateTimeOffset.UtcNow);
        _history.RecordSuccess(JobId, new DateTimeOffset(2026, 12, 14, 8, 0, 0, TimeSpan.Zero), pruned: false);

        var response = await CallAsync(IpcRequestKinds.GetStatus);

        response.Ok.Should().BeTrue();
        response.Status!.AgentVersion.Should().Be("9.9.9");
        response.Status.ServerUrl.Should().Be("https://backup.example:8443/", "the tray opens the console without talking to the server");
        response.Status.Connection.Should().Be(IpcConnectionState.Disconnected, "no stream is open");
        response.Status.Jobs.Select(j => (j.JobId, j.Name, j.Enabled)).Should().BeEquivalentTo([(JobId, "Documents", true), (DisabledJobId, "Archive", false)]);
        response.Status.Jobs.Single(j => j.JobId == JobId).LastSuccess.Should().Be(new DateTimeOffset(2026, 12, 14, 8, 0, 0, TimeSpan.Zero));
        response.Status.Running.Should().BeNull();
    }

    [Fact(Timeout = 60_000)]
    public async Task RunJobNow_IsRefusedToAStandardUser_WhenAllowRunNowIsAdmins()
    {
        await StartAsync(CallerLevel.User, TrayRunPolicy.Admins);

        var response = await CallAsync(IpcRequestKinds.RunJobNow, JobId.ToString("D"));

        response.Ok.Should().BeFalse();
        response.Error.Should().Be(IpcErrors.Forbidden);
        _runs.Started.Should().BeEmpty("nothing was started");
        (await CallAsync(IpcRequestKinds.GetStatus)).Ok.Should().BeTrue("the status stays open to the same user");
    }

    [Fact(Timeout = 60_000)]
    public async Task RunJobNow_StartsTheJobWithTheLocalTrayTrigger_ForAnAdministrator()
    {
        await StartAsync(CallerLevel.Administrator, TrayRunPolicy.Admins);

        var response = await CallAsync(IpcRequestKinds.RunJobNow, JobId.ToString("D"));

        response.Ok.Should().BeTrue();
        response.RunId.Should().Be(_runs.NextRunId);
        _runs.Started.Should().ContainSingle().Which.Should().Be((JobId, RunTrigger.LocalTray));
    }

    [Fact(Timeout = 60_000)]
    public async Task RunJobNow_IsRefusedToEveryone_WhenAllowRunNowIsNone()
    {
        await StartAsync(CallerLevel.Administrator, TrayRunPolicy.None);

        (await CallAsync(IpcRequestKinds.RunJobNow, JobId.ToString("D"))).Error.Should().Be(IpcErrors.Forbidden);
        (await CallAsync(IpcRequestKinds.CancelRun)).Error.Should().Be(IpcErrors.Forbidden);
    }

    [Fact(Timeout = 60_000)]
    public async Task RunJobNow_AcceptsAStandardUser_WhenAllowRunNowIsEveryone()
    {
        await StartAsync(CallerLevel.User, TrayRunPolicy.Everyone);

        (await CallAsync(IpcRequestKinds.RunJobNow, JobId.ToString("D"))).Ok.Should().BeTrue();
    }

    [Theory(Timeout = 60_000)]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-guid")]
    [InlineData("0193c6a4000070008000000000000011")]
    public async Task RunJobNow_WithAnInvalidId_IsInvalid(string? jobId)
    {
        await StartAsync(CallerLevel.Administrator);

        (await CallAsync(IpcRequestKinds.RunJobNow, jobId)).Error.Should().Be(IpcErrors.InvalidRequest);
        _runs.Started.Should().BeEmpty();
    }

    [Fact(Timeout = 60_000)]
    public async Task RunJobNow_ForAnUnknownOrDisabledJob_IsNotFound()
    {
        await StartAsync(CallerLevel.Administrator);

        (await CallAsync(IpcRequestKinds.RunJobNow, Guid.NewGuid().ToString("D"))).Error.Should().Be(IpcErrors.NotFound);
        (await CallAsync(IpcRequestKinds.RunJobNow, DisabledJobId.ToString("D"))).Error.Should().Be(IpcErrors.NotFound);
        _runs.Started.Should().BeEmpty();
    }

    [Fact(Timeout = 60_000)]
    public async Task RunJobNow_WhileARunIsInProgress_IsBusy()
    {
        await StartAsync(CallerLevel.Administrator);
        _runs.Busy = true;

        (await CallAsync(IpcRequestKinds.RunJobNow, JobId.ToString("D"))).Error.Should().Be(IpcErrors.Busy);
    }

    [Fact(Timeout = 60_000)]
    public async Task CancelRun_StopsTheBackupInProgress_OrSaysThereIsNone()
    {
        await StartAsync(CallerLevel.Administrator);

        (await CallAsync(IpcRequestKinds.CancelRun)).Error.Should().Be(IpcErrors.NotRunning);

        _runs.Running = Guid.CreateVersion7();
        var response = await CallAsync(IpcRequestKinds.CancelRun);

        response.Ok.Should().BeTrue();
        response.RunId.Should().Be(_runs.Running);
        _runs.CancelCalls.Should().Be(2);
    }

    [Fact(Timeout = 60_000)]
    public async Task GetLogPath_IsForAdministrators_AndNeedsAPathInAgentJson()
    {
        await StartAsync(CallerLevel.User, TrayRunPolicy.Everyone);
        (await CallAsync(IpcRequestKinds.GetLogPath)).Error.Should().Be(IpcErrors.Forbidden);
        await _server!.StopAsync(Ct);

        _server = null;
        await StartAsync(CallerLevel.Administrator);
        (await CallAsync(IpcRequestKinds.GetLogPath)).Error.Should().Be(IpcErrors.NotAvailable);
        await _server!.StopAsync(Ct);

        _server = null;
        _options.Tray.LogPath = Path.Combine(Path.GetTempPath(), "logs");
        await StartAsync(CallerLevel.Administrator);
        (await CallAsync(IpcRequestKinds.GetLogPath)).LogPath.Should().Be(_options.Tray.LogPath);
    }

    [Theory(Timeout = 60_000)]
    [InlineData("Stop")]
    [InlineData("Shutdown")]
    [InlineData("Pause")]
    [InlineData("SetConfig")]
    public async Task ARequestOutsideTheContract_IsRefused_EvenForAnAdministrator(string type)
    {
        await StartAsync(CallerLevel.Administrator, TrayRunPolicy.Everyone);

        (await CallAsync(type)).Error.Should().Be(IpcErrors.UnknownRequest);
        (await CallAsync(IpcRequestKinds.GetStatus)).Ok.Should().BeTrue("the agent carries on");
    }

    [Fact(Timeout = 60_000)]
    public async Task AnotherProtocolVersion_IsRefused()
    {
        await StartAsync();
        await using var client = await ConnectAsync();

        await client.SendAsync(new IpcRequest(2, IpcRequestKinds.GetStatus));

        (await client.ReceiveAsync()).Error.Should().Be(IpcErrors.UnsupportedVersion);
    }

    [Fact(Timeout = 60_000)]
    public async Task AMalformedRequest_IsRefusedAndTheConnectionClosed()
    {
        await StartAsync();
        await using var client = await ConnectAsync();

        await client.SendRawAsync("{ this is not json\n");

        (await client.ReceiveAsync()).Error.Should().Be(IpcErrors.InvalidRequest);
        (await client.ReceiveLineAsync()).Should().BeNull("the server closed the connection");
    }

    [Fact(Timeout = 60_000)]
    public async Task ARequestThatIsTooLong_IsRefusedWithoutBeingBuffered()
    {
        await StartAsync();
        await using var client = await ConnectAsync();

        await client.SendRawAsync(new string('x', IpcProtocol.MaxRequestBytes + 100));

        (await client.ReceiveAsync()).Error.Should().Be(IpcErrors.InvalidRequest);
        (await client.ReceiveLineAsync()).Should().BeNull();
    }

    [Fact(Timeout = 60_000)]
    public async Task ACallerWhoseIdentityCannotBeRead_IsDisconnectedWithoutAnAnswer()
    {
        await StartAsync();
        _resolver.Identity = null;
        await using var client = await ConnectAsync();

        try
        {
            await client.SendAsync(new IpcRequest(IpcProtocol.Version, IpcRequestKinds.GetStatus));
        }
        catch (IOException)
        {
            // The server may already have closed: either way the caller gets no answer.
        }

        (await client.ReceiveLineAsync()).Should().BeNull();
    }

    [Fact(Timeout = 60_000)]
    public async Task SeveralRequests_CanFollowOnOneConnection()
    {
        await StartAsync();
        await using var client = await ConnectAsync();

        for (var i = 0; i < 3; i++)
        {
            await client.SendAsync(new IpcRequest(IpcProtocol.Version, IpcRequestKinds.GetStatus));
            (await client.ReceiveAsync()).Ok.Should().BeTrue();
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task ASubscriber_ReceivesTheEventsOfARun_AndTheStatusFollows()
    {
        await StartAsync();
        await using var client = await ConnectAsync();
        await client.SendAsync(new IpcRequest(IpcProtocol.Version, IpcRequestKinds.SubscribeEvents));
        (await client.ReceiveAsync()).Ok.Should().BeTrue("the subscription is acknowledged");
        var runId = Guid.CreateVersion7();
        var now = DateTimeOffset.UtcNow;

        _outbox.Publish(Event(runId, JobEventType.Started, RunTrigger.LocalTray, now));
        _outbox.Publish(Event(runId, JobEventType.Progress, RunTrigger.LocalTray, now, 0.4));
        (await client.ReceiveAsync()).Event.Should().Be(new IpcEvent(IpcEventKind.Started, runId, JobId, now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMillisecond)), null));
        (await client.ReceiveAsync()).Event!.Percent.Should().Be(0.4);

        var running = _status.GetStatus().Running;
        running!.RunId.Should().Be(runId);
        running.Percent.Should().Be(0.4);

        _outbox.Publish(Event(runId, JobEventType.Failed, RunTrigger.LocalTray, now));
        (await client.ReceiveAsync()).Event!.Kind.Should().Be(IpcEventKind.Failed);
        var status = _status.GetStatus();
        status.Running.Should().BeNull();
        status.Jobs.Single(j => j.JobId == JobId).LastOutcome.Should().Be(IpcRunOutcome.Failed);
    }

    [Fact(Timeout = 60_000)]
    public async Task ARestoreOrMaintenance_IsNotShownByTheTray()
    {
        await StartAsync();
        var now = DateTimeOffset.UtcNow;

        _outbox.Publish(Event(Guid.CreateVersion7(), JobEventType.Started, RunTrigger.FileRestore, now));
        _outbox.Publish(Event(Guid.CreateVersion7(), JobEventType.Started, RunTrigger.IntegrityCheck, now));

        _status.GetStatus().Running.Should().BeNull();
    }

    [Fact(Timeout = 60_000)]
    public async Task OnlyEightClientsListenAtOnce_AndALeavingClientFreesItsPlace()
    {
        await StartAsync();
        var clients = new List<Client>();
        try
        {
            for (var i = 0; i < IpcStatusProvider.MaxSubscribers; i++)
            {
                var client = await ConnectAsync();
                clients.Add(client);
                await client.SendAsync(new IpcRequest(IpcProtocol.Version, IpcRequestKinds.SubscribeEvents));
                (await client.ReceiveAsync()).Ok.Should().BeTrue();
            }

            (await CallAsync(IpcRequestKinds.SubscribeEvents)).Error.Should().Be(IpcErrors.TooManySubscribers);

            await clients[0].DisposeAsync();
            clients.RemoveAt(0);
            await EventuallyAsync(async () => (await CallAsync(IpcRequestKinds.SubscribeEvents)).Ok);
        }
        finally
        {
            foreach (var client in clients)
            {
                await client.DisposeAsync();
            }
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task AClientThatLeavesAbruptly_DoesNotDisturbTheOthers()
    {
        await StartAsync();
        var leaving = await ConnectAsync();
        await leaving.SendRawAsync("{\"v\":1,\"typ");
        await leaving.DisposeAsync();

        (await CallAsync(IpcRequestKinds.GetStatus)).Ok.Should().BeTrue();
    }

    [Fact(Timeout = 60_000)]
    public async Task TheStatus_ReportsTheStreamToTheServer()
    {
        await StartAsync();
        using var connection = new CancellationTokenSource();
        var pump = _outbox.PumpAsync((_, _) => Task.CompletedTask, connection.Token);
        await EventuallyAsync(() => Task.FromResult(_outbox.IsConnected));

        (await CallAsync(IpcRequestKinds.GetStatus)).Status!.Connection.Should().Be(IpcConnectionState.Connected);

        await connection.CancelAsync();
        await pump;
        (await CallAsync(IpcRequestKinds.GetStatus)).Status!.Connection.Should().Be(IpcConnectionState.Disconnected);
    }

    private static JobEvent Event(Guid runId, JobEventType type, RunTrigger trigger, DateTimeOffset at, double? percent = null)
    {
        var jobEvent = new JobEvent
        {
            RunId = runId.ToString("D"),
            JobId = JobId.ToString("D"),
            Type = type,
            Trigger = trigger,
            TimestampUnixMs = at.ToUnixTimeMilliseconds(),
        };
        if (percent is { } done)
        {
            jobEvent.Progress = new ProgressInfo { PercentDone = done };
        }

        return jobEvent;
    }

    private static async Task EventuallyAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!await condition())
        {
            DateTime.UtcNow.Should().BeBefore(deadline, "the condition should hold within 10 s");
            await Task.Delay(20, Ct);
        }
    }

    private sealed class Client(NamedPipeClientStream pipe) : IAsyncDisposable
    {
        private readonly StreamReader _reader = new(pipe, Encoding.UTF8, leaveOpen: true);

        public Task SendAsync(IpcRequest request) => SendRawAsync(IpcJson.Serialize(request) + "\n");

        public async Task SendRawAsync(string text) => await pipe.WriteAsync(Encoding.UTF8.GetBytes(text), Ct);

        public async Task<IpcResponse> ReceiveAsync() =>
            IpcJson.TryParseResponse((await ReceiveLineAsync()).Should().NotBeNull().And.Subject)!;

        /// <returns>Null when the server closed the connection (an end of stream, or a reset under Unix).</returns>
        public async Task<string?> ReceiveLineAsync()
        {
            try
            {
                return await _reader.ReadLineAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct);
            }
            catch (IOException)
            {
                return null;
            }
        }

        public ValueTask DisposeAsync()
        {
            _reader.Dispose();
            return pipe.DisposeAsync();
        }
    }

    private sealed class TestPipeFactory(string name) : IPipeServerFactory
    {
        public NamedPipeServerStream Create() =>
            new(name, PipeDirection.InOut, LocalIpcServer.MaxConnections, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
    }

    private sealed class FakeResolver : ICallerIdentityResolver
    {
        public CallerIdentity? Identity { get; set; }

        public CallerIdentity? Resolve(NamedPipeServerStream pipe) => Identity;
    }

    private sealed class NoSecrets : IJobSecretsClient
    {
        public Task<GetJobSecretsResponse> GetAsync(Guid jobId, Guid runId, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The fake starter never fetches secrets.");
    }

    private sealed class FakeRuns : IRunStarter, IBackupCanceller
    {
        private readonly List<(Guid JobId, RunTrigger Trigger)> _started = [];

        public event EventHandler? RunEnded
        {
            add { }
            remove { }
        }

        public Guid NextRunId { get; } = Guid.CreateVersion7();

        public bool Busy { get; set; }

        public Guid? Running { get; set; }

        public int CancelCalls { get; private set; }

        public IReadOnlyList<(Guid JobId, RunTrigger Trigger)> Started => _started;

        public Guid? TryStart(Guid jobId, JobDefinition job, RunTrigger trigger, IJobSecretsClient secrets)
        {
            if (Busy)
            {
                return null;
            }

            _started.Add((jobId, trigger));
            return NextRunId;
        }

        public Guid? TryCancelBackup()
        {
            CancelCalls++;
            return Running;
        }
    }
}
