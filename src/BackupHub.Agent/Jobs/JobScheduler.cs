using System.Threading.Channels;
using BackupHub.Contracts.V1;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BackupHub.Agent.Jobs;

/// <summary>Stops the backup in progress (the local tray client may ask for it, never for more).</summary>
public interface IBackupCanceller
{
    /// <returns>The id of the run asked to stop, or null when no backup is in progress.</returns>
    Guid? TryCancelBackup();
}

/// <summary>What the scheduler needs from <see cref="RunCoordinator"/>: start a run, and know when the agent is free again.</summary>
public interface IRunStarter
{
    event EventHandler? RunEnded;

    /// <returns>The run id, or null when a run is already in progress (or the agent is stopping).</returns>
    Guid? TryStart(Guid jobId, JobDefinition job, RunTrigger trigger, IJobSecretsClient secrets);
}

/// <summary>
/// Runs the scheduled jobs on the agent's clock, connected or not (PHASE-05, 05a-2). Each enabled job with a cron has
/// its next occurrence (<see cref="CronPlan"/>, the job's time zone). A due job starts at once if the agent is free;
/// otherwise it waits in a queue that holds a job <b>once</b> (an occurrence that falls during a run of the same job is
/// not doubled, decision 5a-1), and the queue is emptied in order as runs end. At start, a job with <c>catch_up</c>
/// runs once if an occurrence was missed since its last local success (<see cref="JobLocalState"/>).
/// The loop wakes at the next occurrence, at most every <see cref="MaxSleep"/> (a clock moved by the system is seen
/// within that delay), and when the schedule changes or a run ends.
/// </summary>
public sealed partial class JobScheduler : BackgroundService
{
    /// <summary>The longest sleep between two looks at the wall clock.</summary>
    public static readonly TimeSpan MaxSleep = TimeSpan.FromMinutes(1);

    private readonly ScheduleState _schedule;
    private readonly IRunStarter _runs;
    private readonly JobLocalState _history;
    private readonly IJobSecretsClient _secrets;
    private readonly TimeProvider _time;
    private readonly ILogger<JobScheduler> _logger;
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, ScheduledJob> _jobs = [];
    private readonly List<Guid> _pending = [];
    private IReadOnlyList<JobDefinition>? _known;

    /// <param name="secrets">For the scheduled runs: the stream open at the time of the run.</param>
    public JobScheduler(ScheduleState schedule, IRunStarter runs, JobLocalState history, IJobSecretsClient secrets, TimeProvider time, ILogger<JobScheduler> logger)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        ArgumentNullException.ThrowIfNull(runs);
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        _schedule = schedule;
        _runs = runs;
        _history = history;
        _secrets = secrets;
        _time = time;
        _logger = logger;
        _schedule.Changed += (_, _) => Wake();
        _runs.RunEnded += (_, _) => Wake();
    }

    /// <summary>The jobs waiting for the agent to be free, in order.</summary>
    public IReadOnlyList<Guid> Pending
    {
        get
        {
            lock (_gate)
            {
                return [.. _pending];
            }
        }
    }

    /// <summary>The next occurrence of a job; null when it is not scheduled (disabled, on demand, unreadable).</summary>
    public DateTimeOffset? NextOccurrence(Guid jobId)
    {
        lock (_gate)
        {
            return _jobs.TryGetValue(jobId, out var job) ? job.Next : null;
        }
    }

    /// <summary>
    /// At start, once: reads the schedule, then queues every enabled job with <c>catch_up</c> that missed an occurrence
    /// since its last success (or since it reached the agent), once whatever the number missed.
    /// </summary>
    public void CatchUp(DateTimeOffset now)
    {
        lock (_gate)
        {
            Refresh(now);
            foreach (var (id, job) in _jobs)
            {
                if (!job.Definition.CatchUp || _history.Get(id) is not { } history)
                {
                    continue;
                }

                if (job.Plan.MissedBetween(history.LastSuccess ?? history.FirstSeen, now))
                {
                    LogCatchingUp(_logger, id);
                    Enqueue(id);
                }
            }
        }
    }

    /// <summary>Queues the jobs due at <paramref name="now"/>, starts the first waiting one if the agent is free.</summary>
    /// <returns>When to look again: the next occurrence, at most <see cref="MaxSleep"/> away.</returns>
    public DateTimeOffset Tick(DateTimeOffset now)
    {
        lock (_gate)
        {
            Refresh(now);
            var next = now + MaxSleep;
            foreach (var (id, job) in _jobs)
            {
                if (job.Next is { } due && due <= now)
                {
                    Enqueue(id);
                    // From now, not from the due time: occurrences missed while the agent slept are not replayed one by one.
                    job.Next = job.Plan.NextAfter(now);
                }

                if (job.Next is { } upcoming && upcoming < next)
                {
                    next = upcoming;
                }
            }

            StartPending();
            return next;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        CatchUp(_time.GetUtcNow());
        while (!stoppingToken.IsCancellationRequested)
        {
            var wakeAt = Tick(_time.GetUtcNow());
            var delay = wakeAt - _time.GetUtcNow();
            using var sleep = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            var timer = delay > TimeSpan.Zero ? Task.Delay(delay, _time, sleep.Token) : Task.CompletedTask;
            var signal = _wake.Reader.WaitToReadAsync(sleep.Token).AsTask();
            try
            {
                await Task.WhenAny(timer, signal);
            }
            finally
            {
                await sleep.CancelAsync();
            }

            _wake.Reader.TryRead(out _);
            try
            {
                await Task.WhenAll(timer, signal);
            }
            catch (OperationCanceledException)
            {
                // The losing wait, cancelled above; or the agent is stopping (the loop condition).
            }
        }
    }

    private void Wake() => _wake.Writer.TryWrite(true);

    /// <summary>Takes a new schedule into account: a job whose cron and zone did not change keeps its next occurrence.</summary>
    private void Refresh(DateTimeOffset now)
    {
        var definitions = _schedule.Jobs;
        if (ReferenceEquals(definitions, _known))
        {
            return;
        }

        _known = definitions;
        var ids = new HashSet<Guid>();
        foreach (var definition in definitions)
        {
            var id = Guid.ParseExact(definition.JobId, "D");
            ids.Add(id);
            CronPlan? plan = null;
            if (definition.Enabled)
            {
                plan = CronPlan.TryCreate(definition, out var error);
                if (error.Length > 0)
                {
                    LogUnschedulable(_logger, id, error);
                }
            }

            if (plan is null)
            {
                _jobs.Remove(id);
                continue;
            }

            _jobs[id] = _jobs.TryGetValue(id, out var current) && current.Plan.SameAs(plan)
                ? current with { Definition = definition }
                : new ScheduledJob(definition, plan) { Next = plan.NextAfter(now) };
        }

        foreach (var id in _jobs.Keys.Where(id => !ids.Contains(id)).ToList())
        {
            _jobs.Remove(id);
        }

        // A job disabled, made on demand or removed no longer waits.
        _pending.RemoveAll(id => !_jobs.ContainsKey(id));
        _history.Track(ids, now);
    }

    private void Enqueue(Guid id)
    {
        if (_pending.Contains(id))
        {
            LogAlreadyQueued(_logger, id);
            return;
        }

        _pending.Add(id);
    }

    /// <summary>One run at a time on the agent: the first waiting job starts, the next one when it ends.</summary>
    private void StartPending()
    {
        if (_pending.Count == 0)
        {
            return;
        }

        var id = _pending[0];
        // Busy: it keeps its place until the run in progress ends (RunEnded wakes the loop).
        if (_runs.TryStart(id, _jobs[id].Definition, RunTrigger.Scheduled, _secrets) is not null)
        {
            _pending.RemoveAt(0);
        }
    }

    private sealed record ScheduledJob(JobDefinition Definition, CronPlan Plan)
    {
        public DateTimeOffset? Next { get; set; }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {JobId} missed a scheduled run while the agent was stopped: it runs once now")]
    private static partial void LogCatchingUp(ILogger logger, Guid jobId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {JobId} is due but already waiting for the run in progress: not queued twice")]
    private static partial void LogAlreadyQueued(ILogger logger, Guid jobId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {JobId} cannot be scheduled on this agent: {Reason}")]
    private static partial void LogUnschedulable(ILogger logger, Guid jobId, string reason);
}
