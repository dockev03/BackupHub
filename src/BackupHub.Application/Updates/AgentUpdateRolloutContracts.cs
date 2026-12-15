using BackupHub.Domain.Updates;

namespace BackupHub.Application.Updates;

/// <summary>What an administrator asks for: <see cref="AgentIds"/> or <see cref="GroupId"/>, one of the two.</summary>
public sealed record AgentUpdateRolloutRequest(
    Guid PackageId,
    IReadOnlyList<Guid>? AgentIds,
    Guid? GroupId,
    int WaveSize,
    bool PilotFirst,
    bool HaltOnFailure);

/// <summary>One agent of a rollout as the API shows it; <see cref="UpdateStatus"/> is that of its update, when it exists.</summary>
public sealed record AgentUpdateRolloutTargetDto(
    Guid AgentId,
    string AgentName,
    int Wave,
    RolloutTargetState State,
    string? SkipReason,
    Guid? UpdateId,
    AgentUpdateStatus? UpdateStatus,
    string? UpdateReason);

/// <summary>
/// <see cref="InProgress"/>: update asked and not ended; <see cref="Failed"/>: failed, rejected or rolled back;
/// <see cref="Skipped"/>: never asked (including the waves skipped by a halt or a cancel).
/// </summary>
public sealed record AgentUpdateRolloutCounters(int Total, int Waiting, int InProgress, int Succeeded, int Failed, int Skipped);

/// <summary>A rollout; <see cref="Targets"/> is null in lists.</summary>
public sealed record AgentUpdateRolloutDto(
    Guid Id,
    Guid PackageId,
    string Version,
    Guid? GroupId,
    int WaveSize,
    bool PilotFirst,
    bool HaltOnFailure,
    AgentUpdateRolloutStatus Status,
    string? Reason,
    Guid RequestedBy,
    DateTimeOffset RequestedAt,
    DateTimeOffset? FinishedAt,
    int WaveCount,
    AgentUpdateRolloutCounters Counters,
    IReadOnlyList<AgentUpdateRolloutTargetDto>? Targets);

public enum RolloutCreateOutcome
{
    Created,
    PackageNotFound,

    /// <summary>Neither or both of agents and group, an unknown group or agent, too many agents: see the errors.</summary>
    InvalidTargets,

    /// <summary>No agent can take the package (all revoked or of another platform): nothing is created.</summary>
    NoEligibleAgent,
}

public sealed record AgentUpdateRolloutCreation(
    RolloutCreateOutcome Outcome,
    AgentUpdateRolloutDto? Rollout = null,
    IReadOnlyDictionary<string, string[]>? Errors = null,
    IReadOnlyList<AgentUpdateRolloutTargetDto>? Skipped = null);

public enum RolloutCancelOutcome
{
    Cancelled,
    NotFound,

    /// <summary>Already completed, halted or cancelled.</summary>
    NotRunning,
}

public sealed record AgentUpdateRolloutCancellation(RolloutCancelOutcome Outcome, AgentUpdateRolloutDto? Rollout = null);

/// <summary>
/// Rollouts of agent updates of the tenant in scope (10b-3, F41, S11, S19). Waves are sent by <see cref="AdvanceAsync"/>,
/// called by a hosted service: the request that creates a rollout only records it and wakes the service.
/// </summary>
public interface IAgentUpdateRollouts
{
    Task<AgentUpdateRolloutCreation> CreateAsync(AgentUpdateRolloutRequest request, Guid userId, CancellationToken cancellationToken);

    /// <summary>Latest first, without the targets.</summary>
    Task<IReadOnlyList<AgentUpdateRolloutDto>> ListAsync(int limit, CancellationToken cancellationToken);

    Task<AgentUpdateRolloutDto?> GetAsync(Guid rolloutId, CancellationToken cancellationToken);

    /// <summary>Stops the waves not yet sent: the updates already asked go on.</summary>
    Task<AgentUpdateRolloutCancellation> CancelAsync(Guid rolloutId, Guid userId, CancellationToken cancellationToken);

    /// <summary>One step of every rollout still running; returns how many were looked at.</summary>
    Task<int> AdvanceAsync(CancellationToken cancellationToken);
}

/// <summary>Asks the service that sends the waves to look at the rollouts now instead of at its next tick.</summary>
public interface IAgentUpdateRolloutSignal
{
    void Wake();
}

public enum UpdateDispatchOutcome
{
    /// <summary>The agent took the update.</summary>
    Accepted,

    AgentNotFound,
    AgentRevoked,
    PackageNotFound,
    WrongPlatform,

    /// <summary>The agent already has an update in progress.</summary>
    InProgress,

    /// <summary>The update was recorded then failed: the agent did not take it (<see cref="UpdateDispatch.Refusal"/>).</summary>
    Refused,
}

/// <param name="Refusal">Stable code: <c>run_in_progress</c>, <c>update_disabled</c>, <c>agent_cannot_update</c>, <c>agent_offline</c>, <c>agent_timeout</c>, <c>agent_error</c>.</param>
public sealed record UpdateDispatch(UpdateDispatchOutcome Outcome, AgentUpdateDto? Update = null, string? Refusal = null);

/// <summary>
/// Records an update and asks the agent to install it (10b-2), auditing the request accepted or not. Used by the
/// single-agent endpoint and by the rollouts, so both follow the same rules.
/// </summary>
public interface IAgentUpdateDispatcher
{
    Task<UpdateDispatch> DispatchAsync(Guid agentId, Guid packageId, Guid userId, Guid? rolloutId, CancellationToken cancellationToken);
}
