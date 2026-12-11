using BackupHub.Application.Jobs;
using BackupHub.Domain.Databases;

namespace BackupHub.Application.Databases;

/// <summary>A database restore as the API shows it: never a secret.</summary>
public sealed record DatabaseRestoreDto(
    Guid Id,
    Guid AgentId,
    Guid JobId,
    Guid SourceInstanceId,
    string Database,
    string Snapshot,
    Guid TargetInstanceId,
    string TargetDatabase,
    bool Overwrite,
    DatabaseRestoreStatus Status,
    Guid RequestedBy,
    DateTimeOffset RequestedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt,
    long? BytesRestored,
    long? DurationMs,
    string? Message)
{
    public static DatabaseRestoreDto From(DatabaseRestore restore)
    {
        ArgumentNullException.ThrowIfNull(restore);
        return new DatabaseRestoreDto(
            restore.Id,
            restore.AgentId,
            restore.JobId,
            restore.SourceInstanceId,
            restore.Database,
            restore.Snapshot,
            restore.TargetInstanceId,
            restore.TargetDatabase,
            restore.Overwrite,
            restore.Status,
            restore.RequestedBy,
            restore.RequestedAt,
            restore.StartedAt,
            restore.FinishedAt,
            restore.BytesRestored,
            restore.DurationMs,
            restore.Message);
    }
}

/// <summary>A restore as asked through the API (<c>POST /api/v1/databases/{id}/restore</c>): the source instance is in the route.</summary>
/// <param name="Snapshot">Absent: <c>latest</c>.</param>
/// <param name="TargetInstanceId">Absent: the source instance.</param>
/// <param name="TargetDatabase">Absent: <c>&lt;base&gt;_restore_&lt;AAAAMMJJ&gt;</c>.</param>
/// <param name="Overwrite">The target database may exist; the endpoint checks the typed name and the TOTP code first.</param>
public sealed record DatabaseRestoreInput(
    Guid? JobId,
    string? Database,
    string? Snapshot,
    Guid? TargetInstanceId,
    string? TargetDatabase,
    bool Overwrite);

public enum DatabaseRestoreOutcome
{
    /// <summary>Recorded as pending: <see cref="DatabaseRestorePreparation.Request"/> goes to the agent.</summary>
    Prepared,

    /// <summary>The source instance does not exist in the tenant.</summary>
    NotFound,

    /// <summary>A field is invalid: see <see cref="DatabaseRestorePreparation.Errors"/>.</summary>
    Invalid,

    /// <summary>The job is not one of the instance's agent, or does not back up this database of the instance.</summary>
    NotBackedUp,

    /// <summary>The target instance does not exist, or belongs to another agent (F25 comes in phase 07).</summary>
    TargetNotFound,

    /// <summary>The target instance runs another engine than the source.</summary>
    EngineMismatch,

    /// <summary>The engine is restored by hand (Redis, SQLite: docs/DATABASES.md).</summary>
    EngineNotSupported,

    /// <summary>The target is the source database itself, without the overwrite confirmation.</summary>
    OverwriteRequired,

    /// <summary>The agent is revoked.</summary>
    AgentRevoked,
}

/// <summary>What <see cref="IDatabaseRestores.PrepareAsync"/> decided.</summary>
/// <param name="Restore">The pending restore, when prepared.</param>
/// <param name="Request">The request to send to the agent, when prepared.</param>
public sealed record DatabaseRestorePreparation(
    DatabaseRestoreOutcome Outcome,
    DatabaseRestoreDto? Restore = null,
    Agents.RestoreDatabaseRequest? Request = null,
    IReadOnlyDictionary<string, string[]>? Errors = null)
{
    public static DatabaseRestorePreparation Of(DatabaseRestoreOutcome outcome) => new(outcome);
}

/// <summary>An agent's event of a restore (trigger <c>DATABASE_RESTORE</c>), read from the protocol.</summary>
/// <param name="Status"><see cref="DatabaseRestoreStatus.Running"/> for <c>STARTED</c>, otherwise a final status.</param>
public sealed record DatabaseRestoreEvent(
    Guid RestoreId,
    Guid JobId,
    DatabaseRestoreStatus Status,
    long TimestampUnixMs,
    long? Bytes,
    long? DurationMs,
    string? Message);

/// <summary>
/// Database restores of the tenant in scope (06b, F22, S19). The API prepares them, the agent's events (and its
/// heartbeat) move them on, and the agent may fetch the secrets of a restore while it is pending or running only.
/// </summary>
public interface IDatabaseRestores
{
    Task<DatabaseRestoreDto?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Latest first, at most <paramref name="limit"/>, optionally of one instance (source or target).</summary>
    Task<IReadOnlyList<DatabaseRestoreDto>> ListAsync(Guid? instanceId, int limit, CancellationToken cancellationToken);

    /// <summary>
    /// Checks a restore asked by <paramref name="userId"/> (the overwrite confirmation is the endpoint's) and records it
    /// as pending, with the request for the agent. Nothing is recorded when it is refused.
    /// </summary>
    Task<DatabaseRestorePreparation> PrepareAsync(Guid sourceInstanceId, DatabaseRestoreInput input, Guid userId, CancellationToken cancellationToken);

    /// <summary>The agent did not take the restore (offline, busy, refused): it ends as failed with <paramref name="reason"/>.</summary>
    Task MarkNotStartedAsync(Guid restoreId, string reason, CancellationToken cancellationToken);

    /// <summary>An event of the agent named by the certificate; refused for another agent's or another job's restore.</summary>
    Task<RunEventOutcome> RecordEventAsync(Guid agentId, DatabaseRestoreEvent restoreEvent, CancellationToken cancellationToken);

    /// <summary>True when this id is a restore of this agent (the heartbeat's running id may be a run or a restore).</summary>
    Task<bool> ReportRunningAsync(Guid agentId, Guid restoreId, CancellationToken cancellationToken);

    /// <summary>Marks lost the pending or running restores without news since <paramref name="silentSince"/>; returns how many.</summary>
    Task<int> MarkLostAsync(DateTimeOffset silentSince, CancellationToken cancellationToken);

    /// <summary>
    /// The secrets of a pending or running restore of this agent: the repository of its job and the stored password of
    /// its target instance only. Another agent's, an ended or an unknown restore is denied alike.
    /// </summary>
    Task<JobSecretsResult> GetSecretsAsync(Guid agentId, Guid restoreId, CancellationToken cancellationToken);
}
