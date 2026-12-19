using System.Threading.Channels;
using BackupHub.Agent.Jobs;
using BackupHub.Contracts.V1;

namespace BackupHub.Agent.Ipc;

/// <summary>
/// What the tray client sees: the jobs the server scheduled on this machine, how the last backups ended and the run in
/// progress. Read from the agent's own state and from the events it publishes; nothing here asks the server. The last
/// outcome of a job is kept in memory only (the history file holds the last success): after a restart it is unknown
/// until the next run.
/// </summary>
public sealed class IpcStatusProvider : IDisposable
{
    /// <summary>Tray clients listening at once; one per logged-on session is plenty.</summary>
    public const int MaxSubscribers = 8;

    private const int SubscriberBacklog = 64;

    private readonly ScheduleState _schedule;
    private readonly JobLocalState _history;
    private readonly Func<Guid, DateTimeOffset?> _nextRun;
    private readonly JobEventOutbox _outbox;
    private readonly string _agentVersion;
    private readonly Func<string?> _consoleUrl;
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, (IpcRunOutcome Outcome, DateTimeOffset At)> _last = [];
    private readonly List<Subscription> _subscribers = [];
    private IpcRunProgress? _running;

    public IpcStatusProvider(ScheduleState schedule, JobLocalState history, Func<Guid, DateTimeOffset?> nextRun, JobEventOutbox outbox, string agentVersion, Func<string?>? consoleUrl = null)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(nextRun);
        ArgumentNullException.ThrowIfNull(outbox);
        _schedule = schedule;
        _history = history;
        _nextRun = nextRun;
        _outbox = outbox;
        _agentVersion = agentVersion;
        _consoleUrl = consoleUrl ?? (() => null);
        outbox.Published += OnPublished;
    }

    public IpcStatus GetStatus()
    {
        IpcRunProgress? running;
        Dictionary<Guid, (IpcRunOutcome Outcome, DateTimeOffset At)> last;
        lock (_gate)
        {
            running = _running;
            last = new Dictionary<Guid, (IpcRunOutcome, DateTimeOffset)>(_last);
        }

        var jobs = new List<IpcJobStatus>();
        foreach (var job in _schedule.Jobs)
        {
            if (!Guid.TryParseExact(job.JobId, "D", out var id))
            {
                continue;
            }

            IpcRunOutcome? outcome = null;
            DateTimeOffset? finished = null;
            if (last.TryGetValue(id, out var end))
            {
                (outcome, finished) = (end.Outcome, end.At);
            }

            jobs.Add(new IpcJobStatus(id, job.Name, job.Enabled, _history.Get(id)?.LastSuccess, outcome, finished, job.Enabled ? _nextRun(id) : null));
        }

        return new IpcStatus(
            _outbox.IsConnected ? IpcConnectionState.Connected : IpcConnectionState.Disconnected,
            _agentVersion,
            jobs,
            running,
            _consoleUrl());
    }

    /// <returns>Null when <see cref="MaxSubscribers"/> clients already listen.</returns>
    public Subscription? TrySubscribe()
    {
        lock (_gate)
        {
            if (_subscribers.Count >= MaxSubscribers)
            {
                return null;
            }

            var subscription = new Subscription(this);
            _subscribers.Add(subscription);
            return subscription;
        }
    }

    public void Dispose() => _outbox.Published -= OnPublished;

    private void OnPublished(JobEvent jobEvent)
    {
        // Backups only: restores and maintenance share the run slot but are not what the tray shows.
        if (jobEvent.Trigger is not (RunTrigger.Scheduled or RunTrigger.Manual or RunTrigger.LocalTray)
            || !Guid.TryParse(jobEvent.RunId, out var runId)
            || !Guid.TryParse(jobEvent.JobId, out var jobId))
        {
            return;
        }

        var at = DateTimeOffset.FromUnixTimeMilliseconds(jobEvent.TimestampUnixMs);
        IpcEvent? ipcEvent = null;
        lock (_gate)
        {
            switch (jobEvent.Type)
            {
                case JobEventType.Started:
                    _running = new IpcRunProgress(runId, jobId, at, null);
                    ipcEvent = new IpcEvent(IpcEventKind.Started, runId, jobId, at, null);
                    break;
                case JobEventType.Progress when _running?.RunId == runId:
                    var percent = jobEvent.Progress?.PercentDone;
                    _running = _running with { Percent = percent };
                    ipcEvent = new IpcEvent(IpcEventKind.Progress, runId, jobId, at, percent);
                    break;
                case JobEventType.Succeeded or JobEventType.Failed or JobEventType.Cancelled:
                    var (kind, outcome) = jobEvent.Type switch
                    {
                        JobEventType.Succeeded => (IpcEventKind.Succeeded, IpcRunOutcome.Succeeded),
                        JobEventType.Failed => (IpcEventKind.Failed, IpcRunOutcome.Failed),
                        _ => (IpcEventKind.Cancelled, IpcRunOutcome.Cancelled),
                    };
                    if (_running?.RunId == runId)
                    {
                        _running = null;
                    }

                    if (_last.Count >= ScheduleState.MaxJobs && !_last.ContainsKey(jobId))
                    {
                        // A job removed from the schedule leaves its entry behind: bounded, never unbounded.
                        _last.Remove(_last.Keys.First());
                    }

                    _last[jobId] = (outcome, at);
                    ipcEvent = new IpcEvent(kind, runId, jobId, at, null);
                    break;
                default:
                    break;
            }

            if (ipcEvent is not null)
            {
                foreach (var subscriber in _subscribers)
                {
                    subscriber.Offer(ipcEvent);
                }
            }
        }
    }

    private void Unsubscribe(Subscription subscription)
    {
        lock (_gate)
        {
            _subscribers.Remove(subscription);
        }
    }

    /// <summary>One listening client. A slow one loses its oldest events: it never holds the agent back.</summary>
    public sealed class Subscription : IDisposable
    {
        private readonly IpcStatusProvider _owner;
        private readonly Channel<IpcEvent> _channel = Channel.CreateBounded<IpcEvent>(
            new BoundedChannelOptions(SubscriberBacklog) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });

        internal Subscription(IpcStatusProvider owner) => _owner = owner;

        public ChannelReader<IpcEvent> Events => _channel.Reader;

        internal void Offer(IpcEvent ipcEvent) => _channel.Writer.TryWrite(ipcEvent);

        public void Dispose()
        {
            _owner.Unsubscribe(this);
            _channel.Writer.TryComplete();
        }
    }
}
