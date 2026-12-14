using BackupHub.Contracts.V1;
using Grpc.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BackupHub.Agent.Jobs;

/// <summary>
/// One run at a time on the agent (PROTOCOL.md, "Timeouts et limites"): a second request is refused while a run is in
/// progress, nothing waits (decision 04c). A run lives apart from the stream that started it: it goes on through a
/// reconnection, and its events go through <see cref="JobEventOutbox"/>. STARTED, then PROGRESS at most once per
/// second, then SUCCEEDED, FAILED or CANCELLED. Stopping the agent cancels the run in progress. A success is written to
/// the local history (<see cref="JobLocalState"/>: catch-up and weekly prune), and the end of every run is signalled
/// (<see cref="RunEnded"/>) so that the scheduler starts what waited.
/// Hooks (05b): the pre-hook runs before the backup and, when it fails, the run fails without a backup unless the job
/// continues on that failure (a warning then). The post-hook always runs once the run has started, with its end in
/// <c>BACKUPHUB_RUN_STATUS</c>, even when the agent stops (until the host gives up waiting), and its failure adds a warning without changing the
/// run's end. The run's final event is sent after the post-hook.
/// </summary>
public sealed partial class RunCoordinator(
    BackupExecutor executor,
    HookRunner hooks,
    JobEventOutbox events,
    JobLocalState history,
    TimeProvider timeProvider,
    ILogger<RunCoordinator> logger)
    : IHostedService, IRunStarter, IBackupCanceller, IDisposable
{
    /// <summary>At most one prune a week per job in <see cref="PruneMode.Weekly"/> (the default).</summary>
    public static readonly TimeSpan WeeklyPruneInterval = TimeSpan.FromDays(7);

    private const string AgentFailure = "The run failed on the agent.";

    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _shutdown = new();
    private ActiveRun? _current;
    private bool _stopping;
    private bool _held;

    /// <summary>The run in progress, for the heartbeat; null when none.</summary>
    public Guid? RunningRunId
    {
        get
        {
            lock (_gate)
            {
                return _current?.RunId;
            }
        }
    }

    /// <summary>Raised when a run has ended and the agent is free again (on the run's task, outside the lock).</summary>
    public event EventHandler? RunEnded;

    /// <summary>Starts a run of <paramref name="job"/> unless one is in progress.</summary>
    /// <param name="jobId">The job's id, already checked by the caller.</param>
    /// <param name="secrets">Fetches the job secrets: on the stream the request came from, or the current one for a scheduled run.</param>
    /// <returns>The id of the new run (UUID v7), or null when the agent is busy or stopping.</returns>
    /// <remarks>The upload limit and whether this run prunes are worked out here, at the start, and kept for the whole run.</remarks>
    public Guid? TryStart(Guid jobId, JobDefinition job, RunTrigger trigger, IJobSecretsClient secrets)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(secrets);
        lock (_gate)
        {
            if (_current is not null || _stopping || _held)
            {
                return null;
            }

            var run = new ActiveRun(Guid.CreateVersion7(timeProvider.GetUtcNow()), new CancellationTokenSource(), IsBackup: true);
            _current = run;
            var now = timeProvider.GetUtcNow();
            var uploadLimit = BandwidthPlan.Resolve(job.Bandwidth, now, out var timeZoneUnknown);
            if (timeZoneUnknown)
            {
                LogTimeZoneUnknown(logger, jobId);
            }

            var retention = RetentionPlan.From(job.Retention, PruneDue(jobId, job.Retention, now));
            var paths = job.Sources.Where(s => s.KindCase == JobSource.KindOneofCase.Path).Select(s => s.Path.Path).ToArray();
            var databaseSources = job.Sources.Where(s => s.KindCase == JobSource.KindOneofCase.Database).Select(s => s.Database).ToArray();
            var composeSources = job.Sources.Where(s => s.KindCase == JobSource.KindOneofCase.Compose).Select(s => s.Compose).ToArray();
            var request = new BackupRequest(jobId, run.RunId, paths, [.. job.Excludes], uploadLimit, retention)
            {
                UnsupportedSources = job.Sources.Count - paths.Length - databaseSources.Length - composeSources.Length,
                DatabaseSources = databaseSources,
                ComposeSources = composeSources,
                DockerConsistency = job.DockerConsistency,
            };
            var plan = new HookPlan(job.PreHook, job.PostHook, job.ContinueOnPreHookFailure);
            run.Completion = Task.Run(() => RunAsync(run, request, plan, trigger, secrets), CancellationToken.None);
            LogStarted(logger, jobId, run.RunId, trigger);
            if (uploadLimit is { } limit)
            {
                LogUploadLimit(logger, run.RunId, limit);
            }

            return run.RunId;
        }
    }

    /// <summary>
    /// Starts a database restore (06b) in the run slot unless a run or another restore is in progress: STARTED, then
    /// SUCCEEDED, FAILED or CANCELLED, with the restore's id as run id and the trigger <c>DATABASE_RESTORE</c>. No hook,
    /// nothing in the local history. <see cref="TryCancel"/> stops it like a run.
    /// </summary>
    /// <param name="restore">The restore itself; it throws <see cref="OperationCanceledException"/> when cancelled.</param>
    /// <returns>False when the agent is busy or stopping.</returns>
    public bool TryStartRestore(Guid restoreId, Guid jobId, Func<CancellationToken, Task<Databases.DatabaseRestoreOutcome>> restore)
    {
        ArgumentNullException.ThrowIfNull(restore);
        return TryStartOperation(restoreId, jobId, RunTrigger.DatabaseRestore, directory: null, async cancellation =>
        {
            var outcome = await restore(cancellation);
            return at => JobEvents.RestoreFinished(restoreId, jobId, at, outcome);
        });
    }

    /// <summary>
    /// Starts a file restore (07a-2) in the run slot unless a run or another restore is in progress, like
    /// <see cref="TryStartRestore"/>, with the trigger <c>FILE_RESTORE</c>; every event names the restore folder.
    /// </summary>
    /// <param name="directory">The folder the restore writes into, named by the agent.</param>
    /// <returns>False when the agent is busy or stopping.</returns>
    public bool TryStartFileRestore(Guid restoreId, Guid jobId, string directory, Func<CancellationToken, Task<Restores.FileRestoreOutcome>> restore)
    {
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(restore);
        return TryStartOperation(restoreId, jobId, RunTrigger.FileRestore, directory, async cancellation =>
        {
            var outcome = await restore(cancellation);
            return at => JobEvents.FileRestoreFinished(restoreId, jobId, at, outcome);
        });
    }

    /// <summary>
    /// Starts a maintenance operation (07b: integrity check, restore test, snapshot deletion) in the run slot unless a
    /// run or another operation is in progress, like <see cref="TryStartRestore"/>: STARTED, then the event
    /// <paramref name="operation"/> builds, or CANCELLED. No hook, nothing in the local history.
    /// </summary>
    /// <returns>False when the agent is busy or stopping.</returns>
    public bool TryStartMaintenance(Guid operationId, Guid jobId, RunTrigger trigger, Func<CancellationToken, Task<Func<DateTimeOffset, JobEvent>>> operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        return TryStartOperation(operationId, jobId, trigger, directory: null, operation);
    }

    private bool TryStartOperation(Guid restoreId, Guid jobId, RunTrigger trigger, string? directory, Func<CancellationToken, Task<Func<DateTimeOffset, JobEvent>>> restore)
    {
        lock (_gate)
        {
            if (_current is not null || _stopping || _held)
            {
                return false;
            }

            var run = new ActiveRun(restoreId, new CancellationTokenSource(), IsBackup: false);
            _current = run;
            run.Completion = Task.Run(() => RestoreAsync(run, jobId, trigger, directory, restore), CancellationToken.None);
            LogRestoreStarted(logger, restoreId, jobId, trigger);
            return true;
        }
    }

    private async Task RestoreAsync(ActiveRun run, Guid jobId, RunTrigger trigger, string? directory, Func<CancellationToken, Task<Func<DateTimeOffset, JobEvent>>> restore)
    {
        var cancellation = run.Cancellation.Token;
        JobEvent Named(JobEvent jobEvent)
        {
            jobEvent.RestoreDirectory = directory ?? string.Empty;
            return jobEvent;
        }

        try
        {
            events.Publish(Named(JobEvents.Started(run.RunId, jobId, trigger, timeProvider.GetUtcNow())));
            JobEvent final;
            try
            {
                var finish = await restore(cancellation);
                final = finish(timeProvider.GetUtcNow());
            }
            catch (Exception e) when (cancellation.IsCancellationRequested
                && e is OperationCanceledException or RpcException { StatusCode: StatusCode.Cancelled })
            {
                final = JobEvents.Cancelled(run.RunId, jobId, trigger, timeProvider.GetUtcNow());
            }
#pragma warning disable CA1031 // A restore always ends with an event; the details stay in the agent's log.
            catch (Exception e)
#pragma warning restore CA1031
            {
                final = JobEvents.Failed(run.RunId, jobId, trigger, timeProvider.GetUtcNow(), trigger is RunTrigger.DatabaseRestore or RunTrigger.FileRestore
                    ? "The restore failed on the agent."
                    : "The operation failed on the agent.");
                LogCrashed(logger, jobId, run.RunId, e);
            }

            LogFinished(logger, jobId, run.RunId, final.Type);
            events.Publish(Named(final));
        }
        finally
        {
            lock (_gate)
            {
                _current = null;
                run.Cancellation.Dispose();
            }

            RunEnded?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Each run, or once a week per job (the default): a prune rewrites packs and costs a lot on Google Drive.</summary>
    private bool PruneDue(Guid jobId, RetentionPolicy? policy, DateTimeOffset now) =>
        policy?.PruneMode == PruneMode.EachRun
        || history.Get(jobId)?.LastPrune is not { } last
        || now - last >= WeeklyPruneInterval;

    /// <returns>False when <paramref name="runId"/> is not the run in progress.</returns>
    public bool TryCancel(Guid runId)
    {
        lock (_gate)
        {
            if (_current is not { } run || run.RunId != runId)
            {
                return false;
            }

            LogCancelling(logger, runId);
            run.Cancellation.Cancel();
            return true;
        }
    }

    /// <summary>
    /// Stops the backup in progress, whoever started it (the tray client, 09a). A restore or a maintenance operation holds
    /// the same slot but is not a backup: it is left alone.
    /// </summary>
    /// <returns>The id of the run asked to stop, or null when no backup is in progress.</returns>
    public Guid? TryCancelBackup()
    {
        lock (_gate)
        {
            if (_current is not { IsBackup: true } run)
            {
                return null;
            }

            LogCancelling(logger, run.RunId);
            run.Cancellation.Cancel();
            return run.RunId;
        }
    }

    /// <summary>
    /// Reserves the run slot for an agent update (10b-2): no run, restore nor maintenance operation starts until the
    /// returned handle is disposed. Null when something is in progress, another update holds the slot, or the agent stops.
    /// </summary>
    public IDisposable? TryHold()
    {
        lock (_gate)
        {
            if (_current is not null || _stopping || _held)
            {
                return null;
            }

            _held = true;
            return new Hold(this);
        }
    }

    private void Release()
    {
        lock (_gate)
        {
            _held = false;
        }
    }

    private sealed class Hold(RunCoordinator owner) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.Release();
            }
        }
    }

    /// <summary>The run in progress ends, or nothing when there is none.</summary>
    public Task WhenIdleAsync()
    {
        lock (_gate)
        {
            return _current?.Completion ?? Task.CompletedTask;
        }
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Task running;
        lock (_gate)
        {
            _stopping = true;
            _current?.Cancellation.Cancel();
            running = _current?.Completion ?? Task.CompletedTask;
        }

        // The run's post-hook still runs (it may restart what the pre-hook stopped): it is stopped only when the host
        // gives up waiting.
        await using var giveUp = cancellationToken.Register(_shutdown.Cancel);

        try
        {
            await running.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // The host gives up waiting: the child processes die with the agent.
        }
    }

    public void Dispose() => _shutdown.Dispose();

    private async Task RunAsync(ActiveRun run, BackupRequest request, HookPlan plan, RunTrigger trigger, IJobSecretsClient secrets)
    {
        var cancellation = run.Cancellation.Token;
        try
        {
            events.Publish(JobEvents.Started(run.RunId, request.JobId, trigger, timeProvider.GetUtcNow()));
            var throttle = new ProgressThrottle(timeProvider);
            var progress = new InlineProgress(status =>
            {
                if (throttle.TryPass())
                {
                    events.Publish(JobEvents.Progress(run.RunId, request.JobId, trigger, timeProvider.GetUtcNow(), status));
                }
            });

            JobEvent final;
            try
            {
                var outcome = await BackUpAsync(request, plan, secrets, progress, cancellation);
                var end = timeProvider.GetUtcNow();
                if (outcome.Succeeded)
                {
                    history.RecordSuccess(request.JobId, end, outcome.Pruned);
                }

                final = JobEvents.Finished(run.RunId, request.JobId, trigger, end, outcome);
            }
            catch (Exception e) when (cancellation.IsCancellationRequested
                && e is OperationCanceledException or RpcException { StatusCode: StatusCode.Cancelled })
            {
                final = JobEvents.Cancelled(run.RunId, request.JobId, trigger, timeProvider.GetUtcNow());
            }
#pragma warning disable CA1031 // A run always ends with an event; the details stay in the agent's log.
            catch (Exception e)
#pragma warning restore CA1031
            {
                final = JobEvents.Failed(run.RunId, request.JobId, trigger, timeProvider.GetUtcNow(), AgentFailure);
                LogCrashed(logger, request.JobId, run.RunId, e);
            }

            if (plan.PostHook.Length > 0)
            {
                final = await RunPostHookAsync(request, plan.PostHook, final);
            }

            LogFinished(logger, request.JobId, run.RunId, final.Type);

            // Queued before the run stops showing in the heartbeat.
            events.Publish(final);
        }
        finally
        {
            lock (_gate)
            {
                _current = null;
                run.Cancellation.Dispose();
            }

            RunEnded?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>The pre-hook, then the backup unless the pre-hook failed and the job stops on that failure.</summary>
    private async Task<BackupOutcome> BackUpAsync(
        BackupRequest request,
        HookPlan plan,
        IJobSecretsClient secrets,
        IProgress<ResticStatus> progress,
        CancellationToken cancellation)
    {
        string? preHookWarning = null;
        if (plan.PreHook.Length > 0)
        {
            var pre = await hooks.RunAsync(HookStage.Pre, plan.PreHook, request.JobId, request.RunId, runStatus: null, cancellation);
            if (!pre.Succeeded)
            {
                if (!plan.ContinueOnPreHookFailure)
                {
                    LogPreHookStopped(logger, request.JobId, request.RunId);
                    return new BackupOutcome(false, BackupFailure.PreHook, null, pre.Message);
                }

                preHookWarning = pre.Message;
            }
        }

        var outcome = await executor.RunAsync(request, secrets, progress, cancellation);
        return preHookWarning is null ? outcome : outcome with { ErrorMessage = Join(preHookWarning, outcome.ErrorMessage) };
    }

    /// <summary>
    /// Runs the post-hook with the run's end and adds its failure to the final event's message. Only the host giving up
    /// on the agent's stop interrupts it: the final event is then sent as it was.
    /// </summary>
    private async Task<JobEvent> RunPostHookAsync(BackupRequest request, string postHook, JobEvent final)
    {
        var status = final.Type switch
        {
            JobEventType.Succeeded => HookRunner.RunStatus.Succeeded,
            JobEventType.Cancelled => HookRunner.RunStatus.Cancelled,
            _ => HookRunner.RunStatus.Failed,
        };
        HookResult post;
        try
        {
            post = await hooks.RunAsync(HookStage.Post, postHook, request.JobId, request.RunId, status, _shutdown.Token);
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
            return final;
        }
#pragma warning disable CA1031 // The run's end is already known: a broken post-hook only adds a warning.
        catch (Exception e)
#pragma warning restore CA1031
        {
            LogCrashed(logger, request.JobId, request.RunId, e);
            post = new HookResult(false, "Post-hook failed on the agent.");
        }

        if (!post.Succeeded)
        {
            final.ErrorMessage = Join(final.ErrorMessage, post.Message);
        }

        return final;
    }

    /// <summary>Both messages, the first one first, within what the server stores.</summary>
    private static string Join(string? first, string? second)
    {
        var joined = string.IsNullOrEmpty(first) ? second ?? string.Empty
            : string.IsNullOrEmpty(second) ? first
            : $"{first} {second}";
        return joined.Length <= HookRunner.MaxMessageLength ? joined : joined[..(HookRunner.MaxMessageLength - 1)] + "…";
    }

    private sealed record ActiveRun(Guid RunId, CancellationTokenSource Cancellation, bool IsBackup)
    {
        public Task Completion { get; set; } = Task.CompletedTask;
    }

    /// <summary>Called on restic's reading task, unlike <see cref="Progress{T}"/>: the events keep their order.</summary>
    private sealed class InlineProgress(Action<ResticStatus> report) : IProgress<ResticStatus>
    {
        public void Report(ResticStatus value) => report(value);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {JobId}: run {RunId} started ({Trigger})")]
    private static partial void LogStarted(ILogger logger, Guid jobId, Guid runId, RunTrigger trigger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Restore {RestoreId} from the repository of job {JobId} started ({Trigger})")]
    private static partial void LogRestoreStarted(ILogger logger, Guid restoreId, Guid jobId, RunTrigger trigger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Run {RunId}: upload limited to {KiBPerSecond} KiB/s")]
    private static partial void LogUploadLimit(ILogger logger, Guid runId, int kiBPerSecond);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {JobId}: the time zone of the bandwidth windows is unknown on this machine, only the default limit applies")]
    private static partial void LogTimeZoneUnknown(ILogger logger, Guid jobId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Run {RunId}: cancellation requested")]
    private static partial void LogCancelling(ILogger logger, Guid runId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {JobId}, run {RunId} finished: {Type}")]
    private static partial void LogFinished(ILogger logger, Guid jobId, Guid runId, JobEventType type);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {JobId}, run {RunId}: the pre-hook failed, no backup")]
    private static partial void LogPreHookStopped(ILogger logger, Guid jobId, Guid runId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Job {JobId}, run {RunId} failed on the agent")]
    private static partial void LogCrashed(ILogger logger, Guid jobId, Guid runId, Exception exception);
}
