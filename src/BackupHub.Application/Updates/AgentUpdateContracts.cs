using BackupHub.Application.Agents;
using BackupHub.Domain.Updates;

namespace BackupHub.Application.Updates;

/// <summary>A package as the API shows it.</summary>
public sealed record UpdatePackageDto(
    Guid Id,
    string Product,
    string Version,
    string Rid,
    long SizeBytes,
    string Sha256,
    Guid UploadedBy,
    DateTimeOffset UploadedAt)
{
    public static UpdatePackageDto From(AgentUpdatePackage package)
    {
        ArgumentNullException.ThrowIfNull(package);
        return new UpdatePackageDto(package.Id, package.Product, package.Version, package.Rid, package.SizeBytes, package.Sha256, package.UploadedBy, package.UploadedAt);
    }
}

/// <summary>An update as the API shows it.</summary>
public sealed record AgentUpdateDto(
    Guid Id,
    Guid AgentId,
    Guid PackageId,
    string FromVersion,
    string ToVersion,
    AgentUpdateStatus Status,
    string? Reason,
    Guid RequestedBy,
    DateTimeOffset RequestedAt,
    DateTimeOffset LastSeenAt,
    DateTimeOffset? FinishedAt)
{
    public static AgentUpdateDto From(AgentUpdate update)
    {
        ArgumentNullException.ThrowIfNull(update);
        return new AgentUpdateDto(
            update.Id, update.AgentId, update.PackageId, update.FromVersion, update.ToVersion, update.Status, update.Reason,
            update.RequestedBy, update.RequestedAt, update.LastSeenAt, update.FinishedAt);
    }
}

public enum PackageUploadOutcome
{
    Uploaded,

    /// <summary>The signature file is not a minisign signature with a signed comment of the expected form.</summary>
    InvalidSignature,

    /// <summary>Empty, or larger than the limit.</summary>
    InvalidSize,

    /// <summary>A package of the same product, version and platform exists.</summary>
    Duplicate,
}

public sealed record PackageUploadResult(PackageUploadOutcome Outcome, UpdatePackageDto? Package = null);

public enum PackageDeleteOutcome
{
    Deleted,
    NotFound,

    /// <summary>An update of an agent to this package is in progress.</summary>
    InUse,
}

public enum AgentUpdateOutcome
{
    /// <summary>Recorded as pending: <see cref="AgentUpdatePreparation.Request"/> goes to the agent.</summary>
    Prepared,

    AgentNotFound,
    AgentRevoked,
    PackageNotFound,

    /// <summary>The package is for another platform than the agent's.</summary>
    WrongPlatform,

    /// <summary>The agent already has an update in progress.</summary>
    InProgress,
}

public sealed record AgentUpdatePreparation(AgentUpdateOutcome Outcome, AgentUpdateDto? Update = null, UpdateAgentRequest? Request = null)
{
    public static AgentUpdatePreparation Of(AgentUpdateOutcome outcome) => new(outcome);
}

/// <summary>An agent's <c>UpdateEvent</c>, read from the protocol.</summary>
public sealed record AgentUpdateEvent(Guid UpdateId, AgentUpdateStatus Status, string Version, string Reason);

/// <summary>How a recorded event or a request to download was taken.</summary>
public enum AgentUpdateEventOutcome
{
    Recorded,
    Unchanged,

    /// <summary>No update of this agent with this id, in this tenant.</summary>
    Refused,
}

/// <summary>
/// Agent updates of the tenant in scope (10b-2, F41, S11, S19). Packages are stored by the server and served to an agent
/// only while an update of that agent to that package is in progress; the agent checks them itself.
/// </summary>
public interface IAgentUpdates
{
    Task<IReadOnlyList<UpdatePackageDto>> ListPackagesAsync(CancellationToken cancellationToken);

    /// <summary>Reads <paramref name="content"/> to the end (bounded), computes its SHA-256 and stores it with its signature.</summary>
    Task<PackageUploadResult> UploadPackageAsync(Stream content, string signature, Guid userId, CancellationToken cancellationToken);

    Task<PackageDeleteOutcome> DeletePackageAsync(Guid packageId, CancellationToken cancellationToken);

    Task<AgentUpdatePreparation> PrepareAsync(Guid agentId, Guid packageId, Guid userId, CancellationToken cancellationToken);

    /// <summary>The agent did not take the update (offline, refused...): failed with <paramref name="reason"/>.</summary>
    Task MarkNotStartedAsync(Guid updateId, string reason, CancellationToken cancellationToken);

    Task<AgentUpdateDto?> GetAsync(Guid updateId, CancellationToken cancellationToken);

    /// <summary>Latest first, optionally of one agent.</summary>
    Task<IReadOnlyList<AgentUpdateDto>> ListAsync(Guid? agentId, int limit, CancellationToken cancellationToken);

    Task<AgentUpdateEventOutcome> RecordEventAsync(Guid agentId, AgentUpdateEvent updateEvent, CancellationToken cancellationToken);

    /// <summary>The agent said hello with <paramref name="version"/>: an update in progress to that version succeeded.</summary>
    Task ObserveVersionAsync(Guid agentId, string version, CancellationToken cancellationToken);

    /// <summary>
    /// The package of an update of <paramref name="agentId"/> still downloading or pending, opened for reading; null
    /// otherwise (another agent's update, finished, unknown).
    /// </summary>
    Task<Stream?> OpenPackageAsync(Guid agentId, Guid updateId, CancellationToken cancellationToken);

    /// <summary>Updates with no news since <paramref name="silentSince"/> fail with <c>timed_out</c>; returns how many.</summary>
    Task<int> ExpireAsync(DateTimeOffset silentSince, CancellationToken cancellationToken);
}
