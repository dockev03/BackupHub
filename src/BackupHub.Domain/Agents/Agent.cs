namespace BackupHub.Domain.Agents;

/// <summary>A machine running the agent, enrolled with a one-time token (DATA-MODEL.md).</summary>
public sealed class Agent
{
    public const int NameMaxLength = 128;

    private Agent()
    {
    }

    public Guid Id { get; private init; }

    public Guid TenantId { get; private init; }

    /// <summary>Shown in the UI; the host name until renamed.</summary>
    public string Name { get; private set; } = string.Empty;

    public string Hostname { get; private set; } = string.Empty;

    public string Os { get; private set; } = string.Empty;

    public string OsVersion { get; private set; } = string.Empty;

    public string Arch { get; private set; } = string.Empty;

    public string AgentVersion { get; private set; } = string.Empty;

    public string ResticVersion { get; private set; } = string.Empty;

    public string RcloneVersion { get; private set; } = string.Empty;

    /// <summary>Declared by the agent in its local configuration, read-only for the server (S2).</summary>
    public IReadOnlyList<string> AllowedRoots { get; private set; } = [];

    /// <summary>Hook names declared by the agent in its local configuration, read-only for the server (S2).</summary>
    public IReadOnlyList<string> AvailableHooks { get; private set; } = [];

    public AgentStatus Status { get; private set; }

    public DateTimeOffset? LastSeenAt { get; private set; }

    public DateTimeOffset EnrolledAt { get; private init; }

    public static Agent Enroll(Guid id, AgentDescription description, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(description);
        var agent = new Agent
        {
            Id = id,
            Name = description.Hostname.Length <= NameMaxLength ? description.Hostname : description.Hostname[..NameMaxLength],
            Status = AgentStatus.Active,
            EnrolledAt = now.ToUniversalTime(),
        };
        agent.Describe(description);
        return agent;
    }

    /// <summary>A name is trimmed, from 1 to <see cref="NameMaxLength"/> characters, without control characters.</summary>
    public static bool TryNormalizeName(string? name, out string normalized, out string error)
    {
        normalized = name?.Trim() ?? string.Empty;
        if (normalized.Length is 0 or > NameMaxLength)
        {
            error = $"Between 1 and {NameMaxLength} characters.";
            return false;
        }

        if (normalized.Any(char.IsControl))
        {
            error = "No control characters.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    /// <summary>Renames the agent (UI). Returns false when the name is already the current one.</summary>
    /// <exception cref="ArgumentException">The name is not valid: validate with <see cref="TryNormalizeName"/> first.</exception>
    public bool Rename(string name)
    {
        if (!TryNormalizeName(name, out var normalized, out var error))
        {
            throw new ArgumentException(error, nameof(name));
        }

        if (string.Equals(Name, normalized, StringComparison.Ordinal))
        {
            return false;
        }

        Name = normalized;
        return true;
    }

    /// <summary>Updates what the agent reports about itself (enrolment, then each <c>Hello</c>).</summary>
    public void Describe(AgentDescription description)
    {
        ArgumentNullException.ThrowIfNull(description);
        Hostname = description.Hostname;
        Os = description.Os;
        OsVersion = description.OsVersion;
        Arch = description.Arch;
        AgentVersion = description.AgentVersion;
        ResticVersion = description.ResticVersion;
        RcloneVersion = description.RcloneVersion;
    }

    /// <summary>Records the roots and hooks the agent declares locally (each <c>Hello</c>).</summary>
    public void Declare(AgentLocalConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        AllowedRoots = configuration.AllowedRoots;
        AvailableHooks = configuration.AvailableHooks;
    }

    /// <summary>
    /// The agent is refused from now on: its streams are closed and it can no longer connect. False when it was
    /// already revoked (nothing changes).
    /// </summary>
    public bool Revoke()
    {
        if (Status == AgentStatus.Revoked)
        {
            return false;
        }

        Status = AgentStatus.Revoked;
        return true;
    }

    /// <summary>The agent showed a sign of life (<c>Hello</c>, <c>Heartbeat</c>). Never moves back in time.</summary>
    public void MarkSeen(DateTimeOffset now)
    {
        var utc = now.ToUniversalTime();
        if (LastSeenAt is null || utc > LastSeenAt)
        {
            LastSeenAt = utc;
        }
    }
}

public enum AgentStatus
{
    Active,
    Revoked,
}
