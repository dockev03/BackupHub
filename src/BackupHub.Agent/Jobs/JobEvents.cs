using BackupHub.Contracts.V1;

namespace BackupHub.Agent.Jobs;

/// <summary>The <c>JobEvent</c> messages of a run (PROTOCOL.md): built from what the executor reports, never a secret or a file name.</summary>
public static class JobEvents
{
    public static JobEvent Started(Guid runId, Guid jobId, RunTrigger trigger, DateTimeOffset at) =>
        Event(runId, jobId, JobEventType.Started, trigger, at);

    public static JobEvent Progress(Guid runId, Guid jobId, RunTrigger trigger, DateTimeOffset at, ResticStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        var progress = Event(runId, jobId, JobEventType.Progress, trigger, at);
        progress.Progress = new ProgressInfo
        {
            PercentDone = Math.Clamp(status.PercentDone, 0, 1),
            FilesDone = status.FilesDone,
            TotalFiles = status.TotalFiles,
            BytesDone = status.BytesDone,
            TotalBytes = status.TotalBytes,
            ErrorCount = status.ErrorCount,
            SecondsElapsed = status.SecondsElapsed,
            SecondsRemaining = status.SecondsRemaining,
        };
        return progress;
    }

    /// <summary>SUCCEEDED with the restic summary (and a warning when files could not be read), or FAILED with its message.</summary>
    public static JobEvent Finished(Guid runId, Guid jobId, RunTrigger trigger, DateTimeOffset at, BackupOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        if (!outcome.Succeeded || outcome.Summary is not { } summary)
        {
            return Failed(runId, jobId, trigger, at, outcome.ErrorMessage ?? "The backup failed.");
        }

        var succeeded = Event(runId, jobId, JobEventType.Succeeded, trigger, at);
        succeeded.Summary = new RunSummary
        {
            SnapshotId = summary.SnapshotId ?? string.Empty,
            FilesNew = summary.FilesNew,
            FilesChanged = summary.FilesChanged,
            FilesUnmodified = summary.FilesUnmodified,
            DataAddedBytes = summary.DataAddedBytes,
            TotalFilesProcessed = summary.TotalFilesProcessed,
            TotalBytesProcessed = summary.TotalBytesProcessed,
            DurationMs = (long)Math.Round(Math.Max(0, summary.TotalDurationSeconds) * 1000),
            Incomplete = outcome.Incomplete,
            UnreadableFiles = outcome.UnreadableFiles,
            RepositoryInitialized = outcome.RepositoryInitialized,
            Pruned = outcome.Pruned,
        };
        succeeded.ErrorMessage = outcome.ErrorMessage ?? string.Empty;
        return succeeded;
    }

    /// <summary>The end of a database restore (06b): SUCCEEDED with the bytes restored and the duration, or FAILED with its message.</summary>
    public static JobEvent RestoreFinished(Guid restoreId, Guid jobId, DateTimeOffset at, Databases.DatabaseRestoreOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        if (!outcome.Succeeded)
        {
            return Failed(restoreId, jobId, RunTrigger.DatabaseRestore, at, outcome.Message ?? "The restore failed.");
        }

        var succeeded = Event(restoreId, jobId, JobEventType.Succeeded, RunTrigger.DatabaseRestore, at);
        succeeded.Summary = new RunSummary
        {
            TotalBytesProcessed = outcome.Bytes,
            DurationMs = (long)Math.Round(Math.Max(0, outcome.Duration.TotalMilliseconds)),
        };
        succeeded.ErrorMessage = outcome.Message ?? string.Empty;
        return succeeded;
    }

    /// <summary>
    /// The end of a file restore (07a-2): SUCCEEDED with the entries (files and folders) and bytes written and the
    /// duration, or FAILED with its message.
    /// </summary>
    public static JobEvent FileRestoreFinished(Guid restoreId, Guid jobId, DateTimeOffset at, Restores.FileRestoreOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        if (!outcome.Succeeded)
        {
            return Failed(restoreId, jobId, RunTrigger.FileRestore, at, outcome.Message ?? "The restore failed.");
        }

        var succeeded = Event(restoreId, jobId, JobEventType.Succeeded, RunTrigger.FileRestore, at);
        succeeded.Summary = new RunSummary
        {
            TotalFilesProcessed = outcome.Entries,
            TotalBytesProcessed = outcome.Bytes,
            DurationMs = (long)Math.Round(Math.Max(0, outcome.Duration.TotalMilliseconds)),
        };
        succeeded.ErrorMessage = outcome.Message ?? string.Empty;
        return succeeded;
    }

    /// <summary>
    /// The end of a maintenance operation (07b): SUCCEEDED with its duration, its warning and what <paramref name="fill"/>
    /// adds (the integrity result, the restore test report), or FAILED with its message.
    /// </summary>
    public static JobEvent MaintenanceFinished(Guid operationId, Guid jobId, RunTrigger trigger, DateTimeOffset at, Maintenance.MaintenanceOutcome outcome, Action<JobEvent>? fill = null)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        if (!outcome.Succeeded)
        {
            return Failed(operationId, jobId, trigger, at, outcome.Message ?? "The operation failed.");
        }

        var succeeded = Event(operationId, jobId, JobEventType.Succeeded, trigger, at);
        succeeded.Summary = new RunSummary { DurationMs = (long)Math.Round(Math.Max(0, outcome.Duration.TotalMilliseconds)) };
        succeeded.ErrorMessage = outcome.Message ?? string.Empty;
        fill?.Invoke(succeeded);
        return succeeded;
    }

    public static JobEvent Failed(Guid runId, Guid jobId, RunTrigger trigger, DateTimeOffset at, string message)
    {
        var failed = Event(runId, jobId, JobEventType.Failed, trigger, at);
        failed.ErrorMessage = message;
        return failed;
    }

    public static JobEvent Cancelled(Guid runId, Guid jobId, RunTrigger trigger, DateTimeOffset at) =>
        Event(runId, jobId, JobEventType.Cancelled, trigger, at);

    private static JobEvent Event(Guid runId, Guid jobId, JobEventType type, RunTrigger trigger, DateTimeOffset at) => new()
    {
        RunId = runId.ToString("D"),
        JobId = jobId.ToString("D"),
        Type = type,
        TimestampUnixMs = at.ToUnixTimeMilliseconds(),
        Trigger = trigger,
    };
}

/// <summary>Lets one progress report through per <see cref="Interval"/> at most; the others are dropped.</summary>
public sealed class ProgressThrottle(TimeProvider timeProvider)
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    private readonly Lock _gate = new();
    private long? _last;

    public bool TryPass()
    {
        lock (_gate)
        {
            var now = timeProvider.GetTimestamp();
            if (_last is { } last && timeProvider.GetElapsedTime(last, now) < Interval)
            {
                return false;
            }

            _last = now;
            return true;
        }
    }
}
