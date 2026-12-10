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
/// </summary>
public sealed partial class RunCoordinator(BackupExecutor executor, JobEventOutbox events, JobLocalState history, TimeProvider timeProvider, ILogger<RunCoordinator> logger)
    : IHostedService, IRunStarter
{
    /// <summary>At most one prune a week per job in <see cref="PruneMode.Weekly"/> (the default).</summary>
    public static readonly TimeSpan WeeklyPruneInterval = TimeSpan.FromDays(7);

    private const string AgentFailure = "The run failed on the agent.";

    private readonly Lock _gate = new();
    private ActiveRun? _current;
    private bool _stopping;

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
            if (_current is not null || _stopping)
            {
                return null;
            }

            var run = new ActiveRun(Guid.CreateVersion7(timeProvider.GetUtcNow()), new CancellationTokenSource());
            _current = run;
            var now = timeProvider.GetUtcNow();
            var uploadLimit = BandwidthPlan.Resolve(job.Bandwidth, now, out var timeZoneUnknown);
            if (timeZoneUnknown)
            {
                LogTimeZoneUnknown(logger, jobId);
            }

            var retention = RetentionPlan.From(job.Retention, PruneDue(jobId, job.Retention, now));
            var request = new BackupRequest(jobId, run.RunId, [.. job.Sources], [.. job.Excludes], uploadLimit, retention);
            run.Completion = Task.Run(() => RunAsync(run, request, trigger, secrets), CancellationToken.None);
            LogStarted(logger, jobId, run.RunId, trigger);
            if (uploadLimit is { } limit)
            {
                LogUploadLimit(logger, run.RunId, limit);
            }

            return run.RunId;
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

        try
        {
            await running.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // The host gives up waiting: the child processes die with the agent.
        }
    }

    private async Task RunAsync(ActiveRun run, BackupRequest request, RunTrigger trigger, IJobSecretsClient secrets)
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
                var outcome = await executor.RunAsync(request, secrets, progress, cancellation);
                var end = timeProvider.GetUtcNow();
                if (outcome.Succeeded)
                {
                    history.RecordSuccess(request.JobId, end, outcome.Pruned);
                }

                final = JobEvents.Finished(run.RunId, request.JobId, trigger, end, outcome);
                LogFinished(logger, request.JobId, run.RunId, final.Type);
            }
            catch (Exception e) when (cancellation.IsCancellationRequested
                && e is OperationCanceledException or RpcException { StatusCode: StatusCode.Cancelled })
            {
                final = JobEvents.Cancelled(run.RunId, request.JobId, trigger, timeProvider.GetUtcNow());
                LogCancelled(logger, request.JobId, run.RunId);
            }
#pragma warning disable CA1031 // A run always ends with an event; the details stay in the agent's log.
            catch (Exception e)
#pragma warning restore CA1031
            {
                final = JobEvents.Failed(run.RunId, request.JobId, trigger, timeProvider.GetUtcNow(), AgentFailure);
                LogCrashed(logger, request.JobId, run.RunId, e);
            }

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

    private sealed record ActiveRun(Guid RunId, CancellationTokenSource Cancellation)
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

    [LoggerMessage(Level = LogLevel.Information, Message = "Run {RunId}: upload limited to {KiBPerSecond} KiB/s")]
    private static partial void LogUploadLimit(ILogger logger, Guid runId, int kiBPerSecond);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {JobId}: the time zone of the bandwidth windows is unknown on this machine, only the default limit applies")]
    private static partial void LogTimeZoneUnknown(ILogger logger, Guid jobId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Run {RunId}: cancellation requested")]
    private static partial void LogCancelling(ILogger logger, Guid runId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {JobId}, run {RunId} finished: {Type}")]
    private static partial void LogFinished(ILogger logger, Guid jobId, Guid runId, JobEventType type);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {JobId}, run {RunId} cancelled")]
    private static partial void LogCancelled(ILogger logger, Guid jobId, Guid runId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Job {JobId}, run {RunId} failed on the agent")]
    private static partial void LogCrashed(ILogger logger, Guid jobId, Guid runId, Exception exception);
}
