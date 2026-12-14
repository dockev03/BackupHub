using BackupHub.Contracts.V1;

namespace BackupHub.Agent.Updates;

/// <summary>
/// The <c>UpdateEvent</c> messages waiting for a stream (10b-2), in memory: the final state of an update is kept in
/// the journal and sent again by the agent that starts next. A few at most; the oldest go first when full.
/// </summary>
public sealed class UpdateEventOutbox : IDisposable
{
    public const int Capacity = 32;

    private readonly Lock _gate = new();
    private readonly LinkedList<UpdateEvent> _pending = new();
    private readonly SemaphoreSlim _signal = new(0);

    public void Publish(UpdateEvent updateEvent)
    {
        ArgumentNullException.ThrowIfNull(updateEvent);
        lock (_gate)
        {
            if (_pending.Count == Capacity)
            {
                _pending.RemoveFirst();
            }

            _pending.AddLast(updateEvent);
        }

        _signal.Release();
    }

    public void Dispose() => _signal.Dispose();

    /// <summary>Snapshot of what waits, oldest first (tests).</summary>
    public IReadOnlyList<UpdateEvent> Pending()
    {
        lock (_gate)
        {
            return [.. _pending];
        }
    }

    /// <summary>Writes the events as they come, until the stream ends; an event whose write failed stays first.</summary>
    public async Task PumpAsync(Func<AgentMessage, CancellationToken, Task> write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        try
        {
            while (true)
            {
                UpdateEvent? next;
                lock (_gate)
                {
                    next = _pending.First?.Value;
                }

                if (next is null)
                {
                    await _signal.WaitAsync(cancellationToken);
                    continue;
                }

                await write(new AgentMessage { UpdateEvent = next }, cancellationToken);
                lock (_gate)
                {
                    if (_pending.First is { } first && ReferenceEquals(first.Value, next))
                    {
                        _pending.RemoveFirst();
                    }
                }
            }
        }
        catch (Exception e) when (cancellationToken.IsCancellationRequested
            && e is OperationCanceledException or Grpc.Core.RpcException { StatusCode: Grpc.Core.StatusCode.Cancelled })
        {
        }
    }
}
