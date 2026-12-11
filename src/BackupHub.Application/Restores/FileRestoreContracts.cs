using BackupHub.Application.Jobs;
using BackupHub.Domain.Restores;

namespace BackupHub.Application.Restores;

/// <summary>A file restore as the API shows it: never a secret.</summary>
public sealed record FileRestoreDto(
    Guid Id,
    Guid JobId,
    Guid SourceAgentId,
    Guid TargetAgentId,
    bool CrossAgent,
    string SnapshotId,
    IReadOnlyList<string> Paths,
    FileRestoreStatus Status,
    Guid RequestedBy,
    DateTimeOffset RequestedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt,
    string? RestoreDirectory,
    long? EntriesRestored,
    long? BytesRestored,
    long? DurationMs,
    string? Message)
{
    public static FileRestoreDto From(FileRestore restore)
    {
        ArgumentNullException.ThrowIfNull(restore);
        return new FileRestoreDto(
            restore.Id,
            restore.JobId,
            restore.SourceAgentId,
            restore.TargetAgentId,
            restore.CrossAgent,
            restore.SnapshotId,
            [.. restore.Paths],
            restore.Status,
            restore.RequestedBy,
            restore.RequestedAt,
            restore.StartedAt,
            restore.FinishedAt,
            restore.RestoreDirectory,
            restore.EntriesRestored,
            restore.BytesRestored,
            restore.DurationMs,
            restore.Message);
    }
}

/// <summary>A restore as asked through the API (<c>POST /api/v1/jobs/{id}/snapshots/{snapshotId}/restore</c>).</summary>
/// <param name="Paths">Paths of the snapshot; absent or empty: the whole snapshot.</param>
/// <param name="TargetAgentId">Absent: the job's agent. Another agent needs the TOTP code (the endpoint checks it first).</param>
public sealed record FileRestoreInput(IReadOnlyList<string>? Paths, Guid? TargetAgentId);

public enum FileRestoreOutcome
{
    /// <summary>Recorded as pending: <see cref="FileRestorePreparation.Request"/> goes to the target agent.</summary>
    Prepared,

    /// <summary>The job does not exist in the tenant.</summary>
    NotFound,

    /// <summary>A field is invalid: see <see cref="FileRestorePreparation.Errors"/>.</summary>
    Invalid,

    /// <summary>The target agent does not exist in the tenant.</summary>
    TargetNotFound,

    /// <summary>The target agent is revoked.</summary>
    TargetRevoked,
}

/// <summary>What <see cref="IFileRestores.PrepareAsync"/> decided.</summary>
public sealed record FileRestorePreparation(
    FileRestoreOutcome Outcome,
    FileRestoreDto? Restore = null,
    Agents.RestoreFilesRequest? Request = null,
    IReadOnlyDictionary<string, string[]>? Errors = null)
{
    public static FileRestorePreparation Of(FileRestoreOutcome outcome) => new(outcome);
}

/// <summary>An agent's event of a file restore (trigger <c>FILE_RESTORE</c>), read from the protocol.</summary>
/// <param name="Status"><see cref="FileRestoreStatus.Running"/> for <c>STARTED</c>, otherwise a final status.</param>
public sealed record FileRestoreEvent(
    Guid RestoreId,
    Guid JobId,
    FileRestoreStatus Status,
    long TimestampUnixMs,
    string? RestoreDirectory,
    long? Entries,
    long? Bytes,
    long? DurationMs,
    string? Message);

/// <summary>
/// File restores of the tenant in scope (07a-2, F21, F25, S19). The API prepares them, the target agent's events (and
/// its heartbeat) move them on, and only the target agent may fetch the secrets of the source repository, once, while
/// the restore is pending or running.
/// </summary>
public interface IFileRestores
{
    Task<FileRestoreDto?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Latest first, at most <paramref name="limit"/>, optionally of one job and/or one agent (source or target).</summary>
    Task<IReadOnlyList<FileRestoreDto>> ListAsync(Guid? jobId, Guid? agentId, int limit, CancellationToken cancellationToken);

    /// <summary>
    /// Checks a restore asked by <paramref name="userId"/> (the TOTP code for another agent is the endpoint's) and
    /// records it as pending, with the request for the target agent. Nothing is recorded when it is refused.
    /// </summary>
    Task<FileRestorePreparation> PrepareAsync(Guid jobId, string? snapshotId, FileRestoreInput input, Guid userId, CancellationToken cancellationToken);

    /// <summary>The agent did not take the restore (offline, busy, refused): it ends as failed with <paramref name="reason"/>.</summary>
    Task MarkNotStartedAsync(Guid restoreId, string reason, CancellationToken cancellationToken);

    /// <summary>An event of the agent named by the certificate; refused unless it is the restore's target agent and job.</summary>
    Task<RunEventOutcome> RecordEventAsync(Guid agentId, FileRestoreEvent restoreEvent, CancellationToken cancellationToken);

    /// <summary>True when this id is a file restore of this (target) agent.</summary>
    Task<bool> ReportRunningAsync(Guid agentId, Guid restoreId, CancellationToken cancellationToken);

    /// <summary>Marks lost the pending or running restores without news since <paramref name="silentSince"/>; returns how many.</summary>
    Task<int> MarkLostAsync(DateTimeOffset silentSince, CancellationToken cancellationToken);

    /// <summary>
    /// The secrets of the source repository for the target agent of a pending or running restore, the first time only
    /// (F25: they leave for one operation), without any database password. Another agent's, an ended, an unknown or an
    /// already served restore is denied alike; null when <paramref name="restoreId"/> is no file restore of the tenant.
    /// </summary>
    Task<JobSecretsResult?> GetSecretsAsync(Guid agentId, Guid restoreId, CancellationToken cancellationToken);
}
