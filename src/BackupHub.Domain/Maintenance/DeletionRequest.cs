using System.Text.RegularExpressions;

namespace BackupHub.Domain.Maintenance;

/// <summary>
/// The manual deletion of snapshots of a job (07b, F26, SECURITY.md S15): asked by an administrator with a TOTP code,
/// it waits for its grace period (<see cref="OperationStatus.Scheduled"/>, cancellable), then goes to the job's agent,
/// which checks every snapshot again (the job's tag, older than <see cref="MinimumAgeDays"/>) before
/// <c>restic forget</c> and <c>prune</c>.
/// </summary>
public sealed partial class DeletionRequest : MaintenanceOperation
{
    public const int MaxSnapshots = 100;

    private DeletionRequest()
    {
    }

    /// <summary>Full snapshot ids (64 lowercase hexadecimal digits), distinct.</summary>
    public List<string> SnapshotIds { get; private init; } = [];

    /// <summary>When the grace period ends: the deletion is sent from then on.</summary>
    public DateTimeOffset EffectiveAt { get; private init; }

    /// <summary>The tenant's minimum age when the deletion was asked, checked again by the agent.</summary>
    public int MinimumAgeDays { get; private init; }

    public Guid? CancelledBy { get; private set; }

    public static bool IsFullSnapshotId(string? id) => id is not null && FullSnapshotIdPattern().IsMatch(id);

    public static bool IsValidSelection(IReadOnlyCollection<string>? ids) =>
        ids is { Count: >= 1 and <= MaxSnapshots } && ids.All(IsFullSnapshotId) && ids.Distinct(StringComparer.Ordinal).Count() == ids.Count;

    /// <summary>A deletion asked now, effective after <paramref name="grace"/>. The caller checked the job and the snapshots' age.</summary>
    public static DeletionRequest Schedule(
        Guid id,
        Guid jobId,
        Guid agentId,
        IReadOnlyCollection<string> snapshotIds,
        int minimumAgeDays,
        TimeSpan grace,
        Guid requestedBy,
        DateTimeOffset now)
    {
        if (!IsValidSelection(snapshotIds))
        {
            throw new ArgumentException("Not a valid selection of snapshots.", nameof(snapshotIds));
        }

        if (!ProtectionSettings.IsValidMinimumRetention(minimumAgeDays))
        {
            throw new ArgumentOutOfRangeException(nameof(minimumAgeDays), minimumAgeDays, "Not a valid minimum age.");
        }

        if (grace <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(grace), grace, "The grace period is positive.");
        }

        var at = now.ToUniversalTime();
        return new DeletionRequest
        {
            Id = id,
            JobId = jobId,
            AgentId = agentId,
            SnapshotIds = [.. snapshotIds],
            MinimumAgeDays = minimumAgeDays,
            Trigger = OperationTrigger.Manual,
            RequestedBy = requestedBy,
            Status = OperationStatus.Scheduled,
            RequestedAt = at,
            EffectiveAt = at + grace,
            LastSeenAt = at,
        };
    }

    /// <summary>The grace period is over and nothing was sent yet.</summary>
    public bool IsDue(DateTimeOffset now) => Status == OperationStatus.Scheduled && now >= EffectiveAt;

    /// <summary>Cancelled during its grace period only; true when this call cancelled it.</summary>
    public bool Cancel(Guid userId, DateTimeOffset now)
    {
        if (Status != OperationStatus.Scheduled)
        {
            return false;
        }

        Status = OperationStatus.Cancelled;
        CancelledBy = userId;
        var at = now.ToUniversalTime();
        FinishedAt = at;
        LastSeenAt = at;
        return true;
    }

    /// <summary>About to be sent to the agent: no longer cancellable.</summary>
    public bool MarkSent(DateTimeOffset now)
    {
        if (!IsDue(now))
        {
            return false;
        }

        Status = OperationStatus.Pending;
        LastSeenAt = now.ToUniversalTime();
        return true;
    }

    /// <summary>The agent was offline or busy: back to waiting, sent again at a later pass (still past its grace period).</summary>
    public bool Postpone()
    {
        if (Status != OperationStatus.Pending)
        {
            return false;
        }

        Status = OperationStatus.Scheduled;
        return true;
    }

    public bool Finish(OperationStatus status, DateTimeOffset finishedAt, long? durationMs, string? message, DateTimeOffset now) =>
        End(status, finishedAt, durationMs, message, now);

    [GeneratedRegex(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex FullSnapshotIdPattern();
}
