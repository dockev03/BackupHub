using BackupHub.Domain.Jobs;

namespace BackupHub.Application.Jobs;

/// <summary>A run as the server shows it (the read API comes in 04d-2).</summary>
public sealed record JobRunDto(
    Guid Id,
    Guid JobId,
    Guid AgentId,
    RunTrigger Trigger,
    RunStatus Status,
    DateTimeOffset StartedAt,
    DateTimeOffset? FinishedAt,
    string? SnapshotId,
    long? FilesNew,
    long? FilesChanged,
    long? FilesUnmodified,
    long? DataAddedBytes,
    long? TotalBytesProcessed,
    long? DurationMs,
    string? ErrorMessage);

/// <summary>An agent's <c>JobEvent</c>, already read from the protocol. <c>PROGRESS</c> is not stored.</summary>
/// <param name="Status">The run's state after the event: <see cref="RunStatus.Running"/> for <c>STARTED</c>.</param>
/// <param name="Summary">The summary of a <c>SUCCEEDED</c> event; null when absent or unreadable.</param>
/// <param name="Message">The error of <c>FAILED</c>, or a warning on <c>SUCCEEDED</c>; without secret.</param>
/// <param name="RepositoryInitialized">A <c>SUCCEEDED</c> run created the repository (<c>restic init</c>).</param>
public sealed record JobRunEvent(
    Guid RunId,
    Guid JobId,
    RunTrigger Trigger,
    RunStatus Status,
    long TimestampUnixMs,
    RunSummary? Summary,
    string? Message,
    bool RepositoryInitialized = false);

public enum RunEventOutcome
{
    /// <summary>The run was created or changed.</summary>
    Recorded,

    /// <summary>Already known: a replayed event, or an end after the end.</summary>
    Unchanged,

    /// <summary>The job is not one of this agent's in the tenant, or the run belongs to another job or agent.</summary>
    Refused,
}

/// <summary>
/// The runs of the tenant in scope (S19), recorded from the agents. Every write is idempotent (PROTOCOL.md: key
/// <c>run_id</c> + type): the agent replays its events after a reconnection.
/// </summary>
public interface IJobRuns
{
    Task<JobRunDto?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>
    /// The agent accepted a manual run (<c>RunAccepted</c>): the run exists from now on, even if its <c>STARTED</c>
    /// event is lost. No effect when the run is already known.
    /// </summary>
    Task RecordAcceptedAsync(Guid agentId, Guid jobId, Guid runId, CancellationToken cancellationToken);

    /// <summary>
    /// An event of the agent named by the certificate. The job must be one of this agent's (or the run already known
    /// for this job and agent, when the job was deleted since).
    /// </summary>
    Task<RunEventOutcome> RecordEventAsync(Guid agentId, JobRunEvent jobEvent, CancellationToken cancellationToken);

    /// <summary>The agent's heartbeat names its running run: news of it (a lost run comes back).</summary>
    Task ReportRunningAsync(Guid agentId, Guid runId, CancellationToken cancellationToken);

    /// <summary>Marks lost every running run without news since <paramref name="silentSince"/>; returns how many.</summary>
    Task<int> MarkLostAsync(DateTimeOffset silentSince, CancellationToken cancellationToken);
}
