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
}

/// <summary>
/// In-memory registry of the open <c>Connect</c> streams (thread-safe). One stream per agent: registering an agent
/// again closes the previous stream (<see cref="IAgentConnection.Closed"/>).
/// </summary>
public interface IConnectedAgents
{
    /// <summary>Registers a stream; dispose the result when the stream ends.</summary>
    IAgentConnection Register(Guid agentId, Guid tenantId);

    bool IsConnected(Guid agentId);

    /// <summary>Number of agents with an open stream, all tenants together.</summary>
    int Count { get; }
}

/// <summary>An open <c>Connect</c> stream in the registry.</summary>
public interface IAgentConnection : IDisposable
{
    Guid AgentId { get; }

    Guid TenantId { get; }

    DateTimeOffset ConnectedAt { get; }

    /// <summary>Cancelled when the registry closes this stream (a newer one replaced it).</summary>
    CancellationToken Closed { get; }
}
