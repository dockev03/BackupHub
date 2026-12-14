using BackupHub.Agent.Ipc;
using BackupHub.Tray.Ipc;

namespace BackupHub.Tray.Tests;

public sealed class AgentLinkTests : IAsyncDisposable
{
    private static readonly TimeSpan Fast = TimeSpan.FromMilliseconds(40);

    private readonly FakeAgent _agent = new();
    private readonly List<AgentSnapshot> _snapshots = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _running;
    private readonly AgentLink _link;

    public AgentLinkTests()
    {
        _link = new AgentLink(new IpcClient(_agent), TimeProvider.System, retry: Fast, poll: TimeSpan.FromMinutes(5));
        _link.Changed += s =>
        {
            lock (_snapshots)
            {
                _snapshots.Add(s);
            }
        };
        _agent.LogPath = @"C:\logs";
        _running = Task.Run(() => _link.RunAsync(_stop.Token));
    }

    private AgentSnapshot? Last
    {
        get
        {
            lock (_snapshots)
            {
                return _snapshots.LastOrDefault();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _running;
        _stop.Dispose();
    }

    [Fact]
    public async Task PublishesTheStatusAndTheLogFolder()
    {
        await Wait.UntilAsync(() => Last?.Status is not null, "the first snapshot");

        Last!.LogPath.Should().Be(@"C:\logs");
        Last.Status!.Jobs.Should().HaveCount(1);
    }

    [Fact]
    public async Task AnEndOfBackup_ReadsTheStatusAgain()
    {
        await Wait.UntilAsync(() => Last?.Status is not null && _agent.Requests.Any(r => r.Type == IpcRequestKinds.SubscribeEvents), "the subscription");
        var before = _agent.StatusReads;
        var job = TestData.Job("Changed", outcome: IpcRunOutcome.Failed);
        _agent.Status = TestData.Status([job]);

        _agent.Publish(new IpcEvent(IpcEventKind.Failed, Guid.NewGuid(), job.JobId, TestData.Now, null));

        await Wait.UntilAsync(() => Last?.Status?.Jobs.Any(j => j.Name == "Changed") == true, "the new status");
        _agent.StatusReads.Should().BeGreaterThan(before);
    }

    [Fact]
    public async Task Progress_UpdatesThePercentWithoutReadingTheStatus()
    {
        await Wait.UntilAsync(() => Last?.Status is not null && _agent.Requests.Any(r => r.Type == IpcRequestKinds.SubscribeEvents), "the subscription");
        var run = new IpcRunProgress(Guid.NewGuid(), Guid.NewGuid(), TestData.Now, null);
        var before = _agent.StatusReads;
        _agent.Status = TestData.Status(running: run);
        _link.RequestRefresh();
        await Wait.UntilAsync(() => Last?.Status?.Running is not null && _agent.StatusReads == before + 1, "a running status");
        var reads = _agent.StatusReads;

        _agent.Publish(new IpcEvent(IpcEventKind.Progress, run.RunId, run.JobId, TestData.Now, 0.5));

        await Wait.UntilAsync(() => Last?.Status?.Running?.Percent == 0.5, "the percent");
        _agent.StatusReads.Should().Be(reads);
    }

    [Fact]
    public async Task WhenTheAgentStops_TheSnapshotHasNoStatus_ThenTheLinkComesBack()
    {
        await Wait.UntilAsync(() => Last?.Status is not null, "the first snapshot");

        _agent.Up = false;
        _agent.DropSubscribers();
        await Wait.UntilAsync(() => Last?.Status is null, "the stopped snapshot");

        _agent.Up = true;
        await Wait.UntilAsync(() => Last?.Status is not null, "the reconnection");
    }

    [Fact]
    public async Task ARefreshOnDemand_ReadsTheStatusAgain()
    {
        await Wait.UntilAsync(() => Last?.Status is not null && _agent.Requests.Any(r => r.Type == IpcRequestKinds.SubscribeEvents), "the subscription");
        var before = _agent.StatusReads;

        _link.RequestRefresh();

        await Wait.UntilAsync(() => _agent.StatusReads > before, "another read");
    }
}
