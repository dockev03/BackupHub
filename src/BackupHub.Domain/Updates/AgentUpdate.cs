namespace BackupHub.Domain.Updates;

public enum AgentUpdateStatus
{
    /// <summary>Sent to the agent; no news yet.</summary>
    Pending,

    Downloading,

    /// <summary>Checked by the agent and handed to its guard: installing, then waiting for the new version.</summary>
    Installing,

    /// <summary>The new version connected (its commit, or its Hello with the new version).</summary>
    Succeeded,

    /// <summary>The previous version was put back (installation failed, or no connection in time).</summary>
    RolledBack,

    /// <summary>The agent refused the package (signature, platform, version...): nothing installed.</summary>
    Rejected,

    /// <summary>The agent did not take the update, the download failed, or no news for too long.</summary>
    Failed,
}

/// <summary>
/// The update of one agent to one package (10b-2, F41): asked by an administrator (TOTP), sent as <c>UpdateAgent</c>,
/// moved on by the agent's <c>UpdateEvent</c> messages and by its <c>Hello</c>. A final state never changes again.
/// Never a secret.
/// </summary>
public sealed class AgentUpdate
{
    public const int ReasonMaxLength = 64;

    public const int VersionMaxLength = 64;

    private AgentUpdate()
    {
    }

    public Guid Id { get; private init; }

    public Guid TenantId { get; private init; }

    public Guid AgentId { get; private init; }

    /// <summary>No key: the history stays when the package is deleted.</summary>
    public Guid PackageId { get; private init; }

    public string FromVersion { get; private init; } = string.Empty;

    public string ToVersion { get; private init; } = string.Empty;

    public AgentUpdateStatus Status { get; private set; }

    /// <summary>Stable code of the agent (<c>invalid_signature</c>, <c>no_reconnection</c>...) or of the server.</summary>
    public string? Reason { get; private set; }

    public Guid RequestedBy { get; private init; }

    public DateTimeOffset RequestedAt { get; private init; }

    /// <summary>Server time of the last news: drives the expiry of an update that went silent.</summary>
    public DateTimeOffset LastSeenAt { get; private set; }

    public DateTimeOffset? FinishedAt { get; private set; }

    public bool IsFinished => IsFinal(Status);

    public static bool IsFinal(AgentUpdateStatus status) =>
        status is AgentUpdateStatus.Succeeded or AgentUpdateStatus.RolledBack or AgentUpdateStatus.Rejected or AgentUpdateStatus.Failed;

    public static AgentUpdate Request(Guid id, Guid tenantId, Guid agentId, AgentUpdatePackage package, string fromVersion, Guid requestedBy, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(package);
        return new AgentUpdate
        {
            Id = id,
            TenantId = tenantId,
            AgentId = agentId,
            PackageId = package.Id,
            FromVersion = Cut(fromVersion, VersionMaxLength),
            ToVersion = package.Version,
            Status = AgentUpdateStatus.Pending,
            RequestedBy = requestedBy,
            RequestedAt = now,
            LastSeenAt = now,
        };
    }

    /// <summary>
    /// Moves the update on. A final state never changes; an earlier state never comes back (events may arrive late or
    /// twice). Returns false when nothing changed.
    /// </summary>
    public bool Apply(AgentUpdateStatus status, string? reason, DateTimeOffset now)
    {
        if (IsFinished || status == AgentUpdateStatus.Pending || status < Status)
        {
            return false;
        }

        LastSeenAt = now;
        if (status == Status)
        {
            return false;
        }

        Status = status;
        if (IsFinal(status))
        {
            Reason = string.IsNullOrEmpty(reason) ? null : Cut(reason, ReasonMaxLength);
            FinishedAt = now;
        }

        return true;
    }

    /// <summary>The agent says hello with <paramref name="version"/>: the target version means the update worked.</summary>
    public bool ObserveVersion(string version, DateTimeOffset now) =>
        !IsFinished && Status != AgentUpdateStatus.Pending && string.Equals(version, ToVersion, StringComparison.Ordinal)
        && Apply(AgentUpdateStatus.Succeeded, null, now);

    /// <summary>No news since <paramref name="silentSince"/>: failed with <c>timed_out</c>.</summary>
    public bool Expire(DateTimeOffset silentSince, DateTimeOffset now) =>
        !IsFinished && LastSeenAt < silentSince && Apply(AgentUpdateStatus.Failed, "timed_out", now);

    private static string Cut(string value, int max) => value.Length <= max ? value : value[..max];
}
