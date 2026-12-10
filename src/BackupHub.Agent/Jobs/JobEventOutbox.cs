using BackupHub.Contracts.V1;
using Grpc.Core;
using Microsoft.Extensions.Logging;

namespace BackupHub.Agent.Jobs;

/// <summary>
/// The <c>JobEvent</c> messages waiting for the <c>Connect</c> stream (PROTOCOL.md). STARTED and the final event are
/// kept while the agent is offline and sent at the next connection, in order (in memory: an agent restart loses
/// them, decision 04c). A progress event is only worth sending now: it is dropped offline and replaced by a newer one
/// still waiting.
/// </summary>
public sealed partial class JobEventOutbox(ILogger<JobEventOutbox> logger) : IDisposable
{
    /// <summary>Events kept offline; beyond, the oldest is dropped.</summary>
    public const int MaxPending = 64;

    private readonly Lock _gate = new();
    private readonly LinkedList<JobEvent> _pending = new();
    private readonly SemaphoreSlim _signal = new(0);
    private bool _connected;

    public void Publish(JobEvent jobEvent)
    {
        ArgumentNullException.ThrowIfNull(jobEvent);
        lock (_gate)
        {
            if (jobEvent.Type == JobEventType.Progress)
            {
                if (!_connected)
                {
                    return;
                }

                if (_pending.Last is { Value.Type: JobEventType.Progress })
                {
                    _pending.RemoveLast();
                }
            }
            else if (_pending.Count(e => e.Type != JobEventType.Progress) >= MaxPending)
            {
                var oldest = _pending.First!;
                while (oldest.Value.Type == JobEventType.Progress)
                {
                    oldest = oldest.Next!;
                }

                _pending.Remove(oldest);
                LogDropped(logger, oldest.Value.RunId, oldest.Value.Type);
            }

            _pending.AddLast(jobEvent);
        }

        _signal.Release();
    }

    /// <summary>The events not sent yet, oldest first.</summary>
    public IReadOnlyList<JobEvent> Pending
    {
        get
        {
            lock (_gate)
            {
                return [.. _pending];
            }
        }
    }

    /// <summary>
    /// Sends the waiting events, then each new one, until <paramref name="cancellationToken"/> ends the stream. An event
    /// leaves the outbox once written; a failed write leaves it for the next connection and ends the pump.
    /// </summary>
    public async Task PumpAsync(Func<AgentMessage, CancellationToken, Task> write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        lock (_gate)
        {
            _connected = true;
        }

        try
        {
            while (true)
            {
                JobEvent? next;
                lock (_gate)
                {
                    next = _pending.First?.Value;
                }

                if (next is null)
                {
                    await _signal.WaitAsync(cancellationToken);
                    continue;
                }

                await write(new AgentMessage { JobEvent = next }, cancellationToken);
                lock (_gate)
                {
                    // Protobuf messages compare by value: remove this very instance (a newer progress may have replaced it).
                    for (var node = _pending.First; node is not null; node = node.Next)
                    {
                        if (ReferenceEquals(node.Value, next))
                        {
                            _pending.Remove(node);
                            break;
                        }
                    }
                }

                LogSent(logger, next.RunId, next.Type);
            }
        }
        catch (Exception e) when (cancellationToken.IsCancellationRequested
            && e is OperationCanceledException or RpcException { StatusCode: StatusCode.Cancelled })
        {
        }
        finally
        {
            lock (_gate)
            {
                _connected = false;
                for (var node = _pending.First; node is not null;)
                {
                    var following = node.Next;
                    if (node.Value.Type == JobEventType.Progress)
                    {
                        _pending.Remove(node);
                    }

                    node = following;
                }
            }
        }
    }

    public void Dispose() => _signal.Dispose();

    [LoggerMessage(Level = LogLevel.Debug, Message = "Run {RunId}: {Type} sent")]
    private static partial void LogSent(ILogger logger, string runId, JobEventType type);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Run {RunId}: {Type} dropped, too many events waiting for the server")]
    private static partial void LogDropped(ILogger logger, string runId, JobEventType type);
}
