using BackupHub.Domain.Databases;

namespace BackupHub.Application.Databases;

/// <summary>A database instance as the API and the agent's schedule see it: never the password, only whether one is stored.</summary>
public sealed record DatabaseInstanceDto(
    Guid Id,
    Guid AgentId,
    string Name,
    DatabaseEngine Engine,
    DatabaseAccessMode Mode,
    string? ContainerId,
    string? ComposeProject,
    string? Host,
    int? Port,
    string? Username,
    bool CredentialsFromContainer,
    bool HasStoredPassword,
    string? FilePath,
    int Revision,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public static DatabaseInstanceDto From(DatabaseInstance instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        return new DatabaseInstanceDto(
            instance.Id,
            instance.AgentId,
            instance.Name,
            instance.Engine,
            instance.Mode,
            instance.ContainerId,
            instance.ComposeProject,
            instance.Host,
            instance.Port,
            instance.Username,
            instance.CredentialsFromContainer,
            instance.HasStoredPassword,
            instance.FilePath,
            instance.Revision,
            instance.CreatedAt,
            instance.UpdatedAt);
    }
}

public enum DatabaseInstanceOutcome
{
    Done,
    NotFound,

    /// <summary>The fields are invalid: see <see cref="DatabaseInstanceResult.Errors"/>.</summary>
    Invalid,

    /// <summary>Another instance of the same agent already has this name (compared without case).</summary>
    DuplicateName,

    AgentNotFound,
    AgentRevoked,

    /// <summary>The container is not in the agent's last Docker discovery (S10).</summary>
    ContainerNotDiscovered,

    /// <summary>The discovered container runs an engine the platform cannot back up yet.</summary>
    EngineNotSupported,

    /// <summary>A job uses the instance: it cannot be deleted (<see cref="DatabaseInstanceResult.Errors"/> lists the jobs under <c>jobs</c>).</summary>
    InUse,
}

public sealed record DatabaseInstanceResult(
    DatabaseInstanceOutcome Outcome,
    DatabaseInstanceDto? Instance = null,
    IReadOnlyDictionary<string, string[]>? Errors = null)
{
    public static DatabaseInstanceResult Of(DatabaseInstanceOutcome outcome) => new(outcome);
}

/// <summary>
/// Database instances of the tenant in scope (F01, S19). Each change is audited, never with the password, and is
/// followed by a <c>SyncSchedule</c> to the instance's agent: its jobs carry the instance's parameters.
/// </summary>
public interface IDatabaseInstances
{
    /// <summary>By name, optionally for one agent.</summary>
    Task<IReadOnlyList<DatabaseInstanceDto>> ListAsync(Guid? agentId, CancellationToken cancellationToken);

    Task<DatabaseInstanceDto?> GetAsync(Guid id, CancellationToken cancellationToken);

    Task<DatabaseInstanceResult> CreateAsync(Guid agentId, DatabaseInstanceInput input, Guid userId, CancellationToken cancellationToken);

    /// <summary>
    /// Creates an instance from a container of the agent's last discovery: engine, port and Compose project come from
    /// it; the credentials are read in the container when it names some, otherwise none are set.
    /// </summary>
    /// <param name="name">Null: the container's name.</param>
    Task<DatabaseInstanceResult> CreateFromDiscoveryAsync(Guid agentId, string? containerId, string? name, Guid userId, CancellationToken cancellationToken);

    /// <summary>Changes the editable fields; the agent stays.</summary>
    Task<DatabaseInstanceResult> UpdateAsync(Guid id, DatabaseInstanceInput input, Guid userId, CancellationToken cancellationToken);

    /// <summary>Deletes the instance, unless a job uses it.</summary>
    Task<DatabaseInstanceResult> DeleteAsync(Guid id, Guid userId, CancellationToken cancellationToken);
}
