using BackupHub.Contracts.V1;
using Grpc.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace BackupHub.Agent.Jobs;

/// <summary>
/// The <c>JobEvent</c> messages waiting for the <c>Connect</c> stream (PROTOCOL.md). STARTED and the final event are
/// kept while the agent is offline, on disk since 05a-3 (<see cref="JobEventStore"/>), and sent at the next
/// connection in order. A progress event is only worth sending now: it is dropped offline, never stored, and replaced
/// by a newer one still waiting.
/// <para>
/// Delivery is at least once: a written event is removed from the file at most a second later, and the events written
/// during the last <see cref="ResendWindow"/> are sent again after a stream that ended in error
/// (<see cref="RequeueRecent"/>), since a write that succeeded may not have reached the server. The server records
/// events idempotently (key <c>run_id</c> + type): a repeat changes nothing in the history.
/// </para>
/// </summary>
public sealed partial class JobEventOutbox : IDisposable
{
    /// <summary>Events kept offline (about a week of runs every 5 minutes); beyond, the oldest is dropped.</summary>
    public const int MaxPending = 10_000;

    /// <summary>How long a written event may still be sent again after the stream fails.</summary>
    public static readonly TimeSpan ResendWindow = TimeSpan.FromMinutes(5);

    /// <summary>The file is rewritten at most this often while events are being sent.</summary>
    public static readonly TimeSpan SaveInterval = TimeSpan.FromSeconds(1);

    private readonly Lock _gate = new();
    private readonly LinkedList<JobEvent> _pending = new();
    private readonly LinkedList<(JobEvent Event, long WrittenAt)> _recent = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly JobEventStore? _store;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private int _kept;
    private bool _connected;
    private bool _dirty;
    private long _savedAt;

    /// <summary>In memory only (tests).</summary>
    public JobEventOutbox(ILogger<JobEventOutbox> logger)
        : this(null, TimeProvider.System, logger)
    {
    }

    /// <summary>Starts with the stored events; an unreadable file is ignored (its events are lost, logged).</summary>
    public JobEventOutbox(JobEventStore? store, TimeProvider time, ILogger<JobEventOutbox> logger)
    {
        ArgumentNullException.ThrowIfNull(time);
        _store = store;
        _time = time;
        _logger = logger ?? NullLogger<JobEventOutbox>.Instance;
        if (store is null)
        {
            return;
        }

        try
        {
            foreach (var stored in store.Load().Where(e => e.Type != JobEventType.Progress).TakeLast(MaxPending))
            {
                _pending.AddLast(stored);
                _kept++;
            }

            if (_kept > 0)
            {
                LogLoaded(_logger, _kept);
                _signal.Release();
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            LogUnreadable(_logger, e);
        }

        // Rewritten from what was read: an unfinished or unreadable tail never sits before the next append.
        Save();
    }

    /// <summary>Raised for every event published, progress included, outside the lock (09a: the local tray client).</summary>
    public event Action<JobEvent>? Published;

    /// <summary>True while the <c>Connect</c> stream is open and the pump is running.</summary>
    public bool IsConnected
    {
        get
        {
            lock (_gate)
            {
                return _connected;
            }
        }
    }

    public void Publish(JobEvent jobEvent)
    {
        ArgumentNullException.ThrowIfNull(jobEvent);
        var queued = true;
        lock (_gate)
        {
            if (jobEvent.Type == JobEventType.Progress)
            {
                if (!_connected)
                {
                    // Not worth sending later, but the local tray client still shows it.
                    queued = false;
                }
                else
                {
                    if (_pending.Last is { Value.Type: JobEventType.Progress })
                    {
                        _pending.RemoveLast();
                    }

                    _pending.AddLast(jobEvent);
                }
            }
            else
            {
                var dropped = false;
                if (_kept >= MaxPending)
                {
                    dropped = DropOldest();
                }

                _pending.AddLast(jobEvent);
                _kept++;
                // Stored before anything else happens: a crash now must not lose it. An append is enough while the
                // file holds exactly the events before this one.
                if (dropped || _dirty)
                {
                    Save();
                }
                else
                {
                    Append(jobEvent);
                }
            }
        }

        if (queued)
        {
            _signal.Release();
        }

        Published?.Invoke(jobEvent);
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
    /// The stream ended in error: the events written during the last <see cref="ResendWindow"/> go back in front of the
    /// waiting ones, in their order, to be sent again on the next stream.
    /// </summary>
    public void RequeueRecent()
    {
        lock (_gate)
        {
            var oldest = _time.GetTimestamp() - (long)(ResendWindow.TotalSeconds * _time.TimestampFrequency);
            var count = 0;
            for (var node = _recent.Last; node is not null; node = node.Previous)
            {
                if (node.Value.WrittenAt < oldest)
                {
                    break;
                }

                _pending.AddFirst(node.Value.Event);
                _kept++;
                count++;
            }

            _recent.Clear();
            while (_kept > MaxPending)
            {
                DropOldest();
            }

            if (count > 0)
            {
                Save();
                LogRequeued(_logger, count);
            }
        }

        _signal.Release();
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
                    if (next is null && _dirty)
                    {
                        // All sent: the file follows at once.
                        Save();
                    }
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
                            if (next.Type != JobEventType.Progress)
                            {
                                _kept--;
                                Remember(next);
                                _dirty = true;
                            }

                            break;
                        }
                    }

                    if (_dirty && _time.GetElapsedTime(_savedAt) >= SaveInterval)
                    {
                        Save();
                    }
                }

                LogSent(_logger, next.RunId, next.Type);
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

                if (_dirty)
                {
                    Save();
                }
            }
        }
    }

    public void Dispose() => _signal.Dispose();

    /// <summary>Under the lock.</summary>
    private void Remember(JobEvent sent)
    {
        var now = _time.GetTimestamp();
        _recent.AddLast((sent, now));
        var oldest = now - (long)(ResendWindow.TotalSeconds * _time.TimestampFrequency);
        while (_recent.First is { } first && (first.Value.WrittenAt < oldest || _recent.Count > MaxPending))
        {
            _recent.RemoveFirst();
        }
    }

    /// <summary>Under the lock: drops the oldest kept event (progress events are not counted).</summary>
    private bool DropOldest()
    {
        var oldest = _pending.First;
        while (oldest is not null && oldest.Value.Type == JobEventType.Progress)
        {
            oldest = oldest.Next;
        }

        if (oldest is null)
        {
            return false;
        }

        _pending.Remove(oldest);
        _kept--;
        LogDropped(_logger, oldest.Value.RunId, oldest.Value.Type);
        return true;
    }

    /// <summary>Under the lock. A failed append leaves the file to be rewritten at the next change.</summary>
    private void Append(JobEvent jobEvent)
    {
        if (_store is null)
        {
            return;
        }

        try
        {
            _store.Append(jobEvent);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _dirty = true;
            LogStoreFailed(_logger, e);
        }
    }

    /// <summary>Under the lock. A failed write keeps the events in memory; the next change tries again.</summary>
    private void Save()
    {
        _savedAt = _time.GetTimestamp();
        if (_store is null)
        {
            _dirty = false;
            return;
        }

        try
        {
            _store.Save(_pending.Where(e => e.Type != JobEventType.Progress));
            _dirty = false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _dirty = true;
            LogStoreFailed(_logger, e);
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Run {RunId}: {Type} sent")]
    private static partial void LogSent(ILogger logger, string runId, JobEventType type);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Run {RunId}: {Type} dropped, too many events waiting for the server")]
    private static partial void LogDropped(ILogger logger, string runId, JobEventType type);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Count} stored job events waiting for the server")]
    private static partial void LogLoaded(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Count} job events written before the stream failed will be sent again")]
    private static partial void LogRequeued(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Stored job events unreadable, ignored")]
    private static partial void LogUnreadable(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Job events could not be stored; kept in memory")]
    private static partial void LogStoreFailed(ILogger logger, Exception exception);
}
