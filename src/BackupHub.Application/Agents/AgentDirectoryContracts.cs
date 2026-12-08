using BackupHub.Domain.Agents;

namespace BackupHub.Application.Agents;

/// <summary>Reading and renaming the agents of the tenant in scope (S19: another tenant's agent is not found).</summary>
public interface IAgentDirectory
{
    /// <summary>Agents by name, at most <see cref="AgentListFilter.MaxResults"/>.</summary>
    Task<IReadOnlyList<AgentSummaryDto>> ListAsync(AgentListFilter filter, CancellationToken cancellationToken);

    Task<AgentDetailDto?> GetAsync(Guid agentId, CancellationToken cancellationToken);

    /// <summary>Renames the agent; the name must already be valid (<see cref="Agent.TryNormalizeName"/>).</summary>
    Task<AgentRenameOutcome> RenameAsync(Guid agentId, string name, Guid userId, CancellationToken cancellationToken);
}

/// <param name="GroupId">Only agents in this group.</param>
/// <param name="TagId">Only agents with this tag.</param>
/// <param name="Presence">Only agents in this state.</param>
/// <param name="Search">Text in the name or the host name, case-insensitive.</param>
public sealed record AgentListFilter(Guid? GroupId = null, Guid? TagId = null, AgentPresence? Presence = null, string? Search = null)
{
    public const int MaxResults = 1000;

    public const int SearchMaxLength = 128;
}

/// <summary>Not stored: computed from the registry of open streams and the agent's status (DATA-MODEL.md).</summary>
public enum AgentPresence
{
    Online,
    Offline,
    Revoked,
}

public enum AgentRenameOutcome
{
    Renamed,
    Unchanged,
    NotFound,
}

/// <summary>A group or a tag as an agent carries it.</summary>
public sealed record AgentLabelRef(Guid Id, string Name, string Color);

public sealed record AgentSummaryDto(
    Guid Id,
    string Name,
    string Hostname,
    string Os,
    string Arch,
    string AgentVersion,
    AgentPresence Presence,
    DateTimeOffset? LastSeenAt,
    DateTimeOffset EnrolledAt,
    IReadOnlyList<AgentLabelRef> Groups,
    IReadOnlyList<AgentLabelRef> Tags);

/// <param name="Certificate">The latest certificate not revoked; null for a revoked agent.</param>
public sealed record AgentDetailDto(
    AgentSummaryDto Summary,
    string OsVersion,
    string ResticVersion,
    string RcloneVersion,
    IReadOnlyList<string> AllowedRoots,
    IReadOnlyList<string> AvailableHooks,
    AgentCertificateDto? Certificate);

public sealed record AgentCertificateDto(string Thumbprint, string SerialNumber, DateTimeOffset NotBefore, DateTimeOffset NotAfter);

/// <summary>Groups and tags of the tenant in scope, and what they carry.</summary>
public interface IAgentLabels
{
    Task<IReadOnlyList<AgentLabelDto>> ListAsync(AgentLabelKind kind, CancellationToken cancellationToken);

    /// <summary>Name and colour must already be valid (<see cref="AgentLabel.TryNormalizeName"/>, <see cref="AgentLabel.TryNormalizeColor"/>).</summary>
    Task<AgentLabelResult> CreateAsync(AgentLabelKind kind, string name, string? color, Guid userId, CancellationToken cancellationToken);

    Task<AgentLabelResult> UpdateAsync(AgentLabelKind kind, Guid labelId, string name, string? color, Guid userId, CancellationToken cancellationToken);

    /// <summary>Deletes the label and takes it off its agents.</summary>
    Task<AgentLabelOutcome> DeleteAsync(AgentLabelKind kind, Guid labelId, Guid userId, CancellationToken cancellationToken);

    /// <summary>Replaces what the agent carries of this kind. Duplicated ids count once.</summary>
    Task<AgentLabelOutcome> AssignAsync(AgentLabelKind kind, Guid agentId, IReadOnlyCollection<Guid> labelIds, Guid userId, CancellationToken cancellationToken);
}

public sealed record AgentLabelDto(Guid Id, string Name, string Color, int AgentCount);

public sealed record AgentLabelResult(AgentLabelOutcome Outcome, AgentLabelDto? Label)
{
    public static AgentLabelResult Of(AgentLabelOutcome outcome) => new(outcome, null);
}

public enum AgentLabelOutcome
{
    Done,

    /// <summary>The label or the agent does not exist in the tenant.</summary>
    NotFound,

    /// <summary>Another label of the same kind has this name (case-insensitive).</summary>
    DuplicateName,

    /// <summary><see cref="AgentLabel.MaxPerKind"/> reached.</summary>
    LimitReached,

    /// <summary>One of the ids to assign is not a label of that kind in the tenant.</summary>
    UnknownLabel,
}
