using BackupHub.Application.Jobs;
using BackupHub.Domain.Maintenance;

namespace BackupHub.Application.Maintenance;

/// <summary>An integrity check as the API shows it.</summary>
public sealed record IntegrityCheckDto(
    Guid Id,
    Guid RepositoryId,
    Guid JobId,
    Guid AgentId,
    int ReadDataPercent,
    OperationTrigger Trigger,
    Guid? RequestedBy,
    OperationStatus Status,
    DateTimeOffset RequestedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt,
    long? DurationMs,
    string? Message,
    bool? Damaged,
    int? ErrorCount,
    IReadOnlyList<string> BrokenPacks,
    IReadOnlyList<string> Errors)
{
    public static IntegrityCheckDto From(IntegrityCheck check)
    {
        ArgumentNullException.ThrowIfNull(check);
        return new IntegrityCheckDto(
            check.Id, check.RepositoryId, check.JobId, check.AgentId, check.ReadDataPercent, check.Trigger, check.RequestedBy, check.Status,
            check.RequestedAt, check.StartedAt, check.FinishedAt, check.DurationMs, check.Message, check.Damaged, check.ErrorCount,
            [.. check.BrokenPacks], [.. check.Errors]);
    }
}

/// <summary>A repository's integrity: its settings, the latest checks (newest first) and what the last finished check says.</summary>
/// <param name="Health"><c>healthy</c>, <c>damaged</c>, <c>failed</c> (the last check could not run) or <c>unknown</c> (never checked).</param>
public sealed record RepositoryIntegrityDto(
    Guid RepositoryId,
    Guid AgentId,
    Guid DestinationId,
    bool Initialized,
    IntegritySettings Settings,
    string Health,
    DateTimeOffset? NextCheckAt,
    IReadOnlyList<IntegrityCheckDto> Checks);

/// <summary>Settings as received from the API: every field is required (a PUT replaces them all).</summary>
public sealed record IntegritySettingsInput(bool? Enabled, int? IntervalDays, int? SubsetPercent, bool? FullMonthly);

/// <summary>A restore test as the API shows it; <see cref="Files"/> is its report.</summary>
public sealed record RestoreTestDto(
    Guid Id,
    Guid JobId,
    Guid AgentId,
    int SampleSize,
    OperationTrigger Trigger,
    Guid? RequestedBy,
    OperationStatus Status,
    DateTimeOffset RequestedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt,
    long? DurationMs,
    string? Message,
    bool? Passed,
    string? SnapshotId,
    long? CandidateFiles,
    bool TemporaryFilesLeft,
    IReadOnlyList<RestoreTestFile> Files)
{
    public static RestoreTestDto From(RestoreTest test)
    {
        ArgumentNullException.ThrowIfNull(test);
        return new RestoreTestDto(
            test.Id, test.JobId, test.AgentId, test.SampleSize, test.Trigger, test.RequestedBy, test.Status, test.RequestedAt, test.StartedAt,
            test.FinishedAt, test.DurationMs, test.Message, test.Passed, test.SnapshotId, test.CandidateFiles, test.TemporaryFilesLeft, [.. test.Files]);
    }
}

/// <summary>A job's restore tests: settings, next planned test and the latest tests (newest first).</summary>
public sealed record JobRestoreTestsDto(Guid JobId, RestoreTestSettings Settings, DateTimeOffset? NextTestAt, IReadOnlyList<RestoreTestDto> Tests);

public sealed record RestoreTestSettingsInput(bool? Enabled, int? IntervalDays, int? SampleSize);

/// <summary>A deletion request as the API shows it.</summary>
public sealed record DeletionRequestDto(
    Guid Id,
    Guid JobId,
    Guid AgentId,
    IReadOnlyList<string> SnapshotIds,
    int MinimumAgeDays,
    Guid? RequestedBy,
    OperationStatus Status,
    DateTimeOffset RequestedAt,
    DateTimeOffset EffectiveAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt,
    Guid? CancelledBy,
    string? Message)
{
    public static DeletionRequestDto From(DeletionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new DeletionRequestDto(
            request.Id, request.JobId, request.AgentId, [.. request.SnapshotIds], request.MinimumAgeDays, request.RequestedBy, request.Status,
            request.RequestedAt, request.EffectiveAt, request.StartedAt, request.FinishedAt, request.CancelledBy, request.Message);
    }
}

/// <summary>The deletion protection of the tenant: the stored values (null: default) and the ones in force.</summary>
public sealed record ProtectionSettingsDto(
    int? MinimumRetentionDays,
    int? DeletionGraceHours,
    int EffectiveMinimumRetentionDays,
    int EffectiveDeletionGraceHours,
    DateTimeOffset? UpdatedAt);

public sealed record ProtectionSettingsInput(int? MinimumRetentionDays, int? DeletionGraceHours);

/// <summary>How a request to start (or schedule) an operation ended.</summary>
public enum MaintenanceOutcome
{
    /// <summary>Accepted by the agent (or, for a deletion, scheduled).</summary>
    Started,

    /// <summary>The repository, job or operation does not exist in the tenant.</summary>
    NotFound,

    /// <summary>A field is invalid: see the errors.</summary>
    Invalid,

    /// <summary>No run created the repository yet.</summary>
    NotInitialized,

    /// <summary>The repository has no job left to borrow the secrets of.</summary>
    NoJob,

    /// <summary>An operation of the same kind is already waiting or running.</summary>
    AlreadyActive,

    AgentOffline,

    /// <summary>The agent runs a backup or another operation.</summary>
    AgentBusy,

    /// <summary>The agent refused or could not be understood (old version, invalid answer, timeout).</summary>
    AgentFailed,

    /// <summary>A snapshot to delete is younger than the tenant's minimum age (S15).</summary>
    SnapshotTooRecent,

    /// <summary>A snapshot to delete is not a snapshot of this job.</summary>
    SnapshotUnknown,

    /// <summary>The operation is not in a state that allows this (a deletion past its grace period, an ended check).</summary>
    NotCancellable,
}

/// <summary>What a start (or schedule, or cancellation) decided.</summary>
public sealed record MaintenanceResult<T>(MaintenanceOutcome Outcome, T? Value = default, IReadOnlyDictionary<string, string[]>? Errors = null, string? AgentMessage = null);

/// <summary>An agent's event of a maintenance operation (triggers <c>INTEGRITY_CHECK</c>, <c>RESTORE_TEST</c>, <c>SNAPSHOT_DELETION</c>).</summary>
/// <param name="Status"><see cref="OperationStatus.Running"/> for <c>STARTED</c>, otherwise a final status.</param>
public sealed record MaintenanceEvent(
    Guid OperationId,
    Guid JobId,
    MaintenanceKind Kind,
    OperationStatus Status,
    long TimestampUnixMs,
    long? DurationMs,
    string? Message)
{
    public IntegrityFindings? Integrity { get; init; }

    public RestoreTestFindings? RestoreTest { get; init; }
}

public enum MaintenanceKind
{
    IntegrityCheck,
    RestoreTest,
    SnapshotDeletion,
}

/// <summary>
/// The maintenance operations of the tenant in scope (07b, F20, F23, F26, S19): integrity checks of the repositories,
/// restore tests of the jobs, deletions of snapshots with their grace period, and the deletion protection. The API and
/// the maintenance pass start them; the agent's events (and its heartbeat) move them on.
/// </summary>
public interface IMaintenance
{
    Task<IReadOnlyList<RepositoryIntegrityDto>> ListIntegrityAsync(CancellationToken cancellationToken);

    Task<RepositoryIntegrityDto?> GetIntegrityAsync(Guid repositoryId, CancellationToken cancellationToken);

    Task<MaintenanceResult<IntegritySettings>> SaveIntegritySettingsAsync(Guid repositoryId, IntegritySettingsInput input, Guid userId, CancellationToken cancellationToken);

    /// <summary>Starts a check now: by <paramref name="userId"/>, or by the maintenance pass when null.</summary>
    Task<MaintenanceResult<IntegrityCheckDto>> StartCheckAsync(Guid repositoryId, Guid? userId, CancellationToken cancellationToken);

    Task<JobRestoreTestsDto?> GetRestoreTestsAsync(Guid jobId, CancellationToken cancellationToken);

    Task<RestoreTestDto?> GetRestoreTestAsync(Guid testId, CancellationToken cancellationToken);

    Task<MaintenanceResult<RestoreTestSettings>> SaveRestoreTestSettingsAsync(Guid jobId, RestoreTestSettingsInput input, Guid userId, CancellationToken cancellationToken);

    Task<MaintenanceResult<RestoreTestDto>> StartRestoreTestAsync(Guid jobId, Guid? userId, CancellationToken cancellationToken);

    /// <summary>Asks the agent to stop a waiting or running integrity check or restore test.</summary>
    Task<MaintenanceResult<bool>> CancelAsync(Guid operationId, Guid userId, CancellationToken cancellationToken);

    Task<IReadOnlyList<DeletionRequestDto>> ListDeletionsAsync(Guid jobId, CancellationToken cancellationToken);

    /// <summary>
    /// Schedules the deletion of snapshots of a job (the TOTP code is the endpoint's): the job's agent lists them first,
    /// each must be this job's and older than the tenant's minimum age (S15).
    /// </summary>
    Task<MaintenanceResult<DeletionRequestDto>> ScheduleDeletionAsync(Guid jobId, IReadOnlyList<string>? snapshotIds, Guid userId, CancellationToken cancellationToken);

    Task<MaintenanceResult<DeletionRequestDto>> CancelDeletionAsync(Guid deletionId, Guid userId, CancellationToken cancellationToken);

    Task<ProtectionSettingsDto> GetProtectionAsync(CancellationToken cancellationToken);

    /// <summary>Saves the protection (the TOTP code is the endpoint's) and sends the new minimum age to every agent of the tenant.</summary>
    Task<MaintenanceResult<ProtectionSettingsDto>> SaveProtectionAsync(ProtectionSettingsInput input, Guid userId, CancellationToken cancellationToken);

    /// <summary>The tenant's minimum age of snapshots, in days (S15).</summary>
    Task<int> MinimumRetentionDaysAsync(CancellationToken cancellationToken);

    /// <summary>
    /// The maintenance pass for the tenant in scope: sends the deletions past their grace period, starts the due checks
    /// and restore tests on connected agents. Returns how many went to an agent.
    /// </summary>
    Task<int> RunDueAsync(CancellationToken cancellationToken);

    /// <summary>An event of the agent named by the certificate; refused unless it is the operation's agent and job.</summary>
    Task<RunEventOutcome> RecordEventAsync(Guid agentId, MaintenanceEvent maintenanceEvent, CancellationToken cancellationToken);

    /// <summary>True when this id is an operation of this agent (its heartbeat names it).</summary>
    Task<bool> ReportRunningAsync(Guid agentId, Guid operationId, CancellationToken cancellationToken);

    /// <summary>Marks lost the waiting or running operations without news since <paramref name="silentSince"/>.</summary>
    Task<int> MarkLostAsync(DateTimeOffset silentSince, CancellationToken cancellationToken);

    /// <summary>True when this id is an operation of this agent: its secrets then carry no database password.</summary>
    Task<bool> IsOperationAsync(Guid agentId, Guid operationId, CancellationToken cancellationToken);
}
