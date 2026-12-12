namespace BackupHub.Domain.Maintenance;

public enum OperationStatus
{
    /// <summary>A deletion request in its grace period: nothing sent yet, still cancellable (F26).</summary>
    Scheduled,

    /// <summary>Recorded and sent to the agent; no news yet.</summary>
    Pending,

    Running,
    Succeeded,
    Failed,
    Cancelled,

    /// <summary>No news for too long: the agent stopped, or its events were lost. Late news ends or revives it.</summary>
    Lost,
}

/// <summary>What asked for an operation.</summary>
public enum OperationTrigger
{
    /// <summary>The server's maintenance pass, on the configured interval.</summary>
    Scheduled,

    /// <summary>An administrator, through the API.</summary>
    Manual,
}

/// <summary>
/// An operation the server asks of the job's agent in its single run slot (07b: integrity check, restore test, snapshot
/// deletion), reported with the run's events (run id = this id), like a restore (07a-2). Every transition is
/// idempotent and a final state never changes again, except <see cref="OperationStatus.Lost"/>, which late news ends
/// or revives. Never a secret.
/// </summary>
public abstract class MaintenanceOperation
{
    /// <summary>Longest message kept from the agent.</summary>
    public const int MessageMaxLength = 1024;

    public Guid Id { get; protected init; }

    public Guid TenantId { get; protected init; }

    /// <summary>The job whose repository is used (its tag, its secrets).</summary>
    public Guid JobId { get; protected init; }

    /// <summary>The job's agent, which runs the operation.</summary>
    public Guid AgentId { get; protected init; }

    public OperationTrigger Trigger { get; protected init; }

    /// <summary>The administrator who asked; null for the maintenance pass.</summary>
    public Guid? RequestedBy { get; protected init; }

    public OperationStatus Status { get; protected set; }

    public DateTimeOffset RequestedAt { get; protected init; }

    public DateTimeOffset? StartedAt { get; protected set; }

    public DateTimeOffset? FinishedAt { get; protected set; }

    /// <summary>Server time of the last news (event, or heartbeat naming the operation): drives <see cref="OperationStatus.Lost"/>.</summary>
    public DateTimeOffset LastSeenAt { get; protected set; }

    public long? DurationMs { get; protected set; }

    /// <summary>The agent's message (masked by the agent), a warning on success, or why the agent did not take it.</summary>
    public string? Message { get; protected set; }

    public static bool IsFinal(OperationStatus status) =>
        status is OperationStatus.Succeeded or OperationStatus.Failed or OperationStatus.Cancelled;

    /// <summary>Waiting for the agent or running: another operation of the same kind is not started meanwhile.</summary>
    public static bool IsActive(OperationStatus status) =>
        status is OperationStatus.Pending or OperationStatus.Running;

    /// <summary>The same operation as an event names: another job, or another agent, is a faulty agent.</summary>
    public bool Matches(Guid jobId, Guid agentId) => JobId == jobId && AgentId == agentId;

    /// <summary><c>STARTED</c>, or a heartbeat naming the operation: running from now on (a lost one comes back). True when something changed.</summary>
    public bool Seen(DateTimeOffset at, DateTimeOffset now)
    {
        if (IsFinal(Status) || Status == OperationStatus.Scheduled)
        {
            return false;
        }

        if (Status is OperationStatus.Pending or OperationStatus.Lost)
        {
            Status = OperationStatus.Running;
            FinishedAt = null;
            StartedAt ??= at.ToUniversalTime();
        }

        LastSeenAt = now.ToUniversalTime();
        return true;
    }

    /// <summary>A pending or running operation without news since <paramref name="silentSince"/> is lost.</summary>
    public bool MarkLostIfSilent(DateTimeOffset silentSince, DateTimeOffset now)
    {
        if (!IsActive(Status) || LastSeenAt >= silentSince)
        {
            return false;
        }

        Status = OperationStatus.Lost;
        FinishedAt = now.ToUniversalTime();
        return true;
    }

    /// <summary>The agent did not take the operation (offline, busy, refused): failed with <paramref name="reason"/>.</summary>
    public bool MarkNotStarted(string reason, DateTimeOffset now)
    {
        if (Status != OperationStatus.Pending)
        {
            return false;
        }

        Status = OperationStatus.Failed;
        var at = now.ToUniversalTime();
        StartedAt = at;
        FinishedAt = at;
        LastSeenAt = at;
        DurationMs = 0;
        Message = Bounded(reason, MessageMaxLength);
        return true;
    }

    /// <summary>
    /// The end, applied once (a replayed event changes nothing); a pending or lost operation accepts it, a scheduled one
    /// (never sent) does not.
    /// </summary>
    /// <returns>True when the operation changed: the caller then records the result of a success.</returns>
    protected bool End(OperationStatus status, DateTimeOffset finishedAt, long? durationMs, string? message, DateTimeOffset now)
    {
        if (!IsFinal(status))
        {
            throw new ArgumentOutOfRangeException(nameof(status), status, "Only a final status ends an operation.");
        }

        if (IsFinal(Status) || Status == OperationStatus.Scheduled)
        {
            return false;
        }

        Status = status;
        var finished = finishedAt.ToUniversalTime();
        StartedAt ??= durationMs is > 0 ? finished - TimeSpan.FromMilliseconds(durationMs.Value) : finished;
        FinishedAt = finished < StartedAt ? StartedAt : finished;
        LastSeenAt = now.ToUniversalTime();
        Message = Bounded(message, MessageMaxLength);
        DurationMs = status == OperationStatus.Succeeded && durationMs is >= 0
            ? durationMs
            : (long)(FinishedAt.Value - StartedAt.Value).TotalMilliseconds;
        return true;
    }

    /// <summary>Trimmed, without NUL (PostgreSQL text refuses it; a faulty agent is not trusted), at most <paramref name="maxLength"/>.</summary>
    protected static string? Bounded(string? text, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var clean = text.Replace("\0", string.Empty, StringComparison.Ordinal).Trim();
        return clean.Length == 0 ? null : clean.Length <= maxLength ? clean : clean[..maxLength];
    }
}
