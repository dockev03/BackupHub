using BackupHub.Domain.Agents;

namespace BackupHub.Application.Agents;

/// <summary>
/// What the <c>Connect</c> stream changes in the database. The agent is the one named by the client certificate and
/// the tenant is already in scope (S19): nothing here comes from a message field.
/// </summary>
public interface IAgentPresence
{
    /// <summary>Records what the agent reports about itself and marks it seen. False when it is missing or not active.</summary>
    Task<bool> HelloAsync(Guid agentId, AgentDescription description, AgentLocalConfiguration configuration, CancellationToken cancellationToken);

    /// <summary>Marks the agent seen. False when it is missing or not active.</summary>
    Task<bool> HeartbeatAsync(Guid agentId, CancellationToken cancellationToken);

    /// <summary>The agent exists in the tenant in scope and is active.</summary>
    Task<bool> IsActiveAsync(Guid agentId, CancellationToken cancellationToken);
}

/// <summary>
/// In-memory registry of the open <c>Connect</c> streams (thread-safe). One stream per agent: registering an agent
/// again closes the previous stream (<see cref="IAgentConnection.Closed"/>). The registry publishes the presence
/// events: online when an agent gets its first stream, offline when its last stream ends.
/// </summary>
public interface IConnectedAgents
{
    /// <summary>Registers a stream; dispose the result when the stream ends.</summary>
    IAgentConnection Register(Guid agentId, Guid tenantId);

    bool IsConnected(Guid agentId);

    /// <summary>Closes the open stream of the agent, if any. False when it had none.</summary>
    bool Close(Guid agentId, AgentStreamCloseReason reason);

    /// <summary>Number of agents with an open stream, all tenants together.</summary>
    int Count { get; }
}

/// <summary>
/// An open <c>Connect</c> stream in the registry. Disposing it ends the stream for the registry: the requests still
/// waiting fail as <see cref="AgentCommandFailure.Disconnected"/>.
/// </summary>
public interface IAgentConnection : IAgentRequestLink, IDisposable
{
    Guid AgentId { get; }

    Guid TenantId { get; }

    DateTimeOffset ConnectedAt { get; }

    /// <summary>Cancelled when the registry closes this stream (see <see cref="CloseReason"/>).</summary>
    CancellationToken Closed { get; }

    /// <summary>Why the registry closed this stream; null while it is open.</summary>
    AgentStreamCloseReason? CloseReason { get; }
}

public enum AgentStreamCloseReason
{
    /// <summary>A newer stream of the same agent took its place.</summary>
    Replaced,

    /// <summary>The agent was revoked: it must not reconnect.</summary>
    Revoked,
}

/// <summary>Revokes an agent of the tenant in scope.</summary>
public interface IAgentRevocation
{
    /// <summary>
    /// Marks the agent revoked and revokes all its certificates (one transaction), audits it, then closes its open
    /// stream. Already revoked: nothing changes, the stream is closed all the same.
    /// </summary>
    Task<AgentRevocationOutcome> RevokeAsync(Guid agentId, Guid userId, CancellationToken cancellationToken);
}

public enum AgentRevocationOutcome
{
    Revoked,
    AlreadyRevoked,
    NotFound,
}
