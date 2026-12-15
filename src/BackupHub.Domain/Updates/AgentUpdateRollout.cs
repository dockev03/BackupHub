namespace BackupHub.Domain.Updates;

public enum AgentUpdateRolloutStatus
{
    /// <summary>Waves are being sent, one after the other.</summary>
    Running,

    /// <summary>Every wave was sent and every update ended (some may have failed when the rollout does not halt).</summary>
    Completed,

    /// <summary>An update failed: the waves not yet sent were skipped (updates already started go on).</summary>
    Halted,

    /// <summary>An administrator stopped it: the waves not yet sent were skipped (updates already started go on).</summary>
    Cancelled,
}

public enum RolloutTargetState
{
    /// <summary>Its wave has not been sent yet.</summary>
    Waiting,

    /// <summary>The update was asked of the agent (see <see cref="AgentUpdateRolloutTarget.UpdateId"/>).</summary>
    Started,

    /// <summary>Not updated: offline, busy, other platform, revoked, rollout halted or cancelled...</summary>
    Skipped,
}

public enum RolloutStepKind
{
    /// <summary>Nothing to do until an update ends.</summary>
    Wait,

    /// <summary>Send the waiting targets of <see cref="RolloutStep.Wave"/>.</summary>
    DispatchWave,

    /// <summary>Stop: an update failed and the rollout halts on failure.</summary>
    Halt,

    /// <summary>Every target is done.</summary>
    Complete,
}

public readonly record struct RolloutStep(RolloutStepKind Kind, int Wave = 0);

/// <summary>What the engine needs to know of a target: <paramref name="UpdateStatus"/> is null until its update exists.</summary>
public readonly record struct RolloutTargetView(int Wave, RolloutTargetState State, AgentUpdateStatus? UpdateStatus);

/// <summary>
/// The update of several agents to one package, by waves (10b-3, F41): the first wave may be a single pilot agent, the
/// next wave only starts once every update of the previous one has ended, and an update that fails halts the rollout
/// (unless asked otherwise). The agents themselves verify and install the package (10b-2); a rollout only orders the
/// <c>UpdateAgent</c> requests. Asked by an administrator with a TOTP code (the code is never stored). Never a secret.
/// </summary>
public sealed class AgentUpdateRollout
{
    public const int MaxTargets = 200;

    public const int MaxWaveSize = 50;

    public const int ReasonMaxLength = 64;

    private AgentUpdateRollout()
    {
    }

    public Guid Id { get; private init; }

    public Guid TenantId { get; private init; }

    /// <summary>No key: the history stays when the package is deleted.</summary>
    public Guid PackageId { get; private init; }

    public string Version { get; private init; } = string.Empty;

    /// <summary>The group the targets came from, when the rollout was asked for a group.</summary>
    public Guid? GroupId { get; private init; }

    public int WaveSize { get; private init; }

    public bool PilotFirst { get; private init; }

    public bool HaltOnFailure { get; private init; }

    public AgentUpdateRolloutStatus Status { get; private set; }

    /// <summary>Stable code: <c>update_failed</c> (halted), <c>cancelled</c>.</summary>
    public string? Reason { get; private set; }

    public Guid RequestedBy { get; private init; }

    public DateTimeOffset RequestedAt { get; private init; }

    public DateTimeOffset? FinishedAt { get; private set; }

    public bool IsFinished => Status != AgentUpdateRolloutStatus.Running;

    public static bool TryValidateWaveSize(int waveSize) => waveSize is >= 1 and <= MaxWaveSize;

    public static AgentUpdateRollout Create(
        Guid id,
        Guid tenantId,
        AgentUpdatePackage package,
        Guid? groupId,
        int waveSize,
        bool pilotFirst,
        bool haltOnFailure,
        Guid requestedBy,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(package);
        if (!TryValidateWaveSize(waveSize))
        {
            throw new ArgumentOutOfRangeException(nameof(waveSize), waveSize, "1 to 50.");
        }

        return new AgentUpdateRollout
        {
            Id = id,
            TenantId = tenantId,
            PackageId = package.Id,
            Version = package.Version,
            GroupId = groupId,
            WaveSize = waveSize,
            PilotFirst = pilotFirst,
            HaltOnFailure = haltOnFailure,
            Status = AgentUpdateRolloutStatus.Running,
            RequestedBy = requestedBy,
            RequestedAt = now,
        };
    }

    /// <summary>
    /// The wave of each of <paramref name="count"/> eligible agents, in order: with a pilot, the first agent alone in
    /// wave 0 (when there are others), then <paramref name="waveSize"/> by wave.
    /// </summary>
    public static int[] AssignWaves(int count, int waveSize, bool pilotFirst)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (!TryValidateWaveSize(waveSize))
        {
            throw new ArgumentOutOfRangeException(nameof(waveSize), waveSize, "1 to 50.");
        }

        var waves = new int[count];
        var pilot = pilotFirst && count > 1 ? 1 : 0;
        for (var i = 0; i < count; i++)
        {
            waves[i] = i < pilot ? 0 : (pilot > 0 ? 1 : 0) + ((i - pilot) / waveSize);
        }

        return waves;
    }

    /// <summary>
    /// What to do next. An update that failed halts first (when asked), whatever the other updates do; otherwise the
    /// lowest wave still waiting is sent once no earlier wave has an update in progress.
    /// </summary>
    public static RolloutStep Decide(bool haltOnFailure, IReadOnlyCollection<RolloutTargetView> targets)
    {
        ArgumentNullException.ThrowIfNull(targets);
        if (haltOnFailure && targets.Any(t => t.State == RolloutTargetState.Started && t.UpdateStatus is { } s && IsFailure(s)))
        {
            return new RolloutStep(RolloutStepKind.Halt);
        }

        var inProgress = targets.Where(t => t.State == RolloutTargetState.Started && t.UpdateStatus is { } s && !AgentUpdate.IsFinal(s)).Select(t => t.Wave).ToList();
        var waiting = targets.Where(t => t.State == RolloutTargetState.Waiting).Select(t => t.Wave).ToList();
        if (waiting.Count > 0)
        {
            var next = waiting.Min();
            return inProgress.Count > 0 && inProgress.Min() < next
                ? new RolloutStep(RolloutStepKind.Wait)
                : new RolloutStep(RolloutStepKind.DispatchWave, next);
        }

        return inProgress.Count > 0 ? new RolloutStep(RolloutStepKind.Wait) : new RolloutStep(RolloutStepKind.Complete);
    }

    /// <summary>Failed, rejected by the agent or rolled back: the agent did not end on the new version.</summary>
    public static bool IsFailure(AgentUpdateStatus status) =>
        status is AgentUpdateStatus.Failed or AgentUpdateStatus.Rejected or AgentUpdateStatus.RolledBack;

    public bool Complete(DateTimeOffset now) => Finish(AgentUpdateRolloutStatus.Completed, null, now);

    public bool Halt(string reason, DateTimeOffset now) => Finish(AgentUpdateRolloutStatus.Halted, reason, now);

    public bool Cancel(DateTimeOffset now) => Finish(AgentUpdateRolloutStatus.Cancelled, "cancelled", now);

    private bool Finish(AgentUpdateRolloutStatus status, string? reason, DateTimeOffset now)
    {
        if (IsFinished)
        {
            return false;
        }

        Status = status;
        Reason = reason is null ? null : (reason.Length <= ReasonMaxLength ? reason : reason[..ReasonMaxLength]);
        FinishedAt = now;
        return true;
    }
}

/// <summary>One agent of a rollout: its wave, whether its update was asked, and why not when it was skipped.</summary>
public sealed class AgentUpdateRolloutTarget
{
    private AgentUpdateRolloutTarget()
    {
    }

    public Guid RolloutId { get; private init; }

    public Guid TenantId { get; private init; }

    public Guid AgentId { get; private init; }

    public int Wave { get; private init; }

    public RolloutTargetState State { get; private set; }

    /// <summary>Stable code of the skip (<c>agent_offline</c>, <c>run_in_progress</c>, <c>package_wrong_platform</c>...).</summary>
    public string? SkipReason { get; private set; }

    /// <summary>The update asked of the agent (also set when the agent was found offline or busy: it is then failed).</summary>
    public Guid? UpdateId { get; private set; }

    public static AgentUpdateRolloutTarget Create(Guid rolloutId, Guid tenantId, Guid agentId, int wave, string? skipReason = null) => new()
    {
        RolloutId = rolloutId,
        TenantId = tenantId,
        AgentId = agentId,
        Wave = wave,
        State = skipReason is null ? RolloutTargetState.Waiting : RolloutTargetState.Skipped,
        SkipReason = skipReason,
    };

    public void Start(Guid updateId)
    {
        State = RolloutTargetState.Started;
        UpdateId = updateId;
        SkipReason = null;
    }

    /// <summary>Only a target still waiting or just refused is skipped: a started update is never taken back.</summary>
    public bool Skip(string reason, Guid? updateId = null)
    {
        if (State == RolloutTargetState.Started && updateId is null)
        {
            return false;
        }

        State = RolloutTargetState.Skipped;
        SkipReason = reason.Length <= AgentUpdateRollout.ReasonMaxLength ? reason : reason[..AgentUpdateRollout.ReasonMaxLength];
        UpdateId = updateId ?? UpdateId;
        return true;
    }
}
