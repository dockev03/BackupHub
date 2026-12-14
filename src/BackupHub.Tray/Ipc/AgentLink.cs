using System.Threading.Channels;
using BackupHub.Agent.Ipc;

namespace BackupHub.Tray.Ipc;

/// <summary>What the link knows at a moment. <see cref="Status"/> is null while the agent does not answer.</summary>
public sealed record AgentSnapshot(IpcStatus? Status, string? LogPath, DateTimeOffset At);

/// <summary>
/// Keeps the tray informed: one status read, then the event subscription, a refresh every <c>poll</c> (next due times,
/// late jobs) and on demand. When the agent stops answering the snapshot becomes "no status" and the connection is
/// retried every <c>retry</c> (10 s in the specification). Killing the tray changes nothing for the agent.
/// </summary>
public sealed class AgentLink(IpcClient client, TimeProvider time, TimeSpan? retry = null, TimeSpan? poll = null)
{
    private readonly TimeSpan _retry = retry ?? TimeSpan.FromSeconds(10);
    private readonly TimeSpan _poll = poll ?? TimeSpan.FromSeconds(30);
    private readonly Channel<bool> _refresh = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    public event Action<AgentSnapshot>? Changed;

    /// <summary>Asks for a status read now (after an action of the user).</summary>
    public void RequestRefresh() => _refresh.Writer.TryWrite(true);

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var status = await client.GetStatusAsync(cancellationToken).ConfigureAwait(false);
                var logPath = await client.GetLogPathAsync(cancellationToken).ConfigureAwait(false);
                Publish(status, logPath);
                var subscription = await client.SubscribeAsync(cancellationToken).ConfigureAwait(false);
                await using (subscription.ConfigureAwait(false))
                {
                    await ListenAsync(subscription, status, logPath, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is AgentUnreachableException or IpcRefusedException)
            {
                Publish(null, null);
            }

            try
            {
                await Task.Delay(_retry, time, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task ListenAsync(IpcSubscription subscription, IpcStatus status, string? logPath, CancellationToken cancellationToken)
    {
        var current = status;
        Task<IpcEvent?>? pending = null;
        while (true)
        {
            pending ??= subscription.ReadAsync(cancellationToken);
            using var iteration = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var tick = WaitRefreshOrPollAsync(iteration.Token);
            var done = await Task.WhenAny(pending, tick).ConfigureAwait(false);
            await iteration.CancelAsync().ConfigureAwait(false);
            await tick.ConfigureAwait(false);
            if (done == pending)
            {
                var ipcEvent = await pending.ConfigureAwait(false) ?? throw new AgentUnreachableException("The agent closed the subscription.");
                pending = null;
                if (ipcEvent.Kind == IpcEventKind.Progress)
                {
                    // Progress is frequent and carries its own number: no need to read the whole status again.
                    current = current with { Running = current.Running is { } run && run.RunId == ipcEvent.RunId ? run with { Percent = ipcEvent.Percent } : current.Running };
                    Publish(current, logPath);
                    continue;
                }
            }

            current = await client.GetStatusAsync(cancellationToken).ConfigureAwait(false);
            Publish(current, logPath);
        }
    }

    private async Task WaitRefreshOrPollAsync(CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(_poll, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            await _refresh.Reader.ReadAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Poll elapsed, or the caller moved on: either way, nothing to report here.
        }
    }

    private void Publish(IpcStatus? status, string? logPath) => Changed?.Invoke(new AgentSnapshot(status, logPath, time.GetUtcNow()));
}
