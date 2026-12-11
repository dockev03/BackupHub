using BackupHub.Domain.Databases;

namespace BackupHub.Application.Agents;

/// <summary>The last Docker discovery of an agent, as the API shows it.</summary>
public sealed record DockerDiscoveryDto(
    Guid AgentId,
    DateTimeOffset CollectedAt,
    string DockerVersion,
    bool Truncated,
    IReadOnlyList<DockerDatabaseContainer> Containers,
    IReadOnlyList<DockerComposeProject> Projects);

public enum DockerDiscoveryOutcome
{
    Discovered,
    AgentNotFound,
    AgentOffline,
    AgentTimeout,
    AgentBusy,

    /// <summary>The agent's local configuration does not enable Docker (<c>ERROR_DISABLED</c>, S10).</summary>
    DockerDisabled,

    /// <summary>The agent could not run docker or reach the daemon; <see cref="DockerDiscoveryAttempt.Message"/> says why.</summary>
    DockerFailed,

    /// <summary>The agent answered something that does not fit the request.</summary>
    InvalidResponse,
}

/// <param name="Message">The agent's message when it failed (fixed texts, never a secret); empty otherwise.</param>
public sealed record DockerDiscoveryAttempt(DockerDiscoveryOutcome Outcome, DockerDiscoveryDto? Discovery = null, string Message = "");

/// <summary>
/// Docker discoveries (F02): asks an agent of the current tenant for its database containers and Compose projects,
/// keeps the last answer per agent and audits each request.
/// </summary>
public interface IDockerDiscoveries
{
    /// <summary>The last discovery of the agent; null when the agent is unknown or was never asked.</summary>
    Task<DockerDiscoveryDto?> GetAsync(Guid agentId, CancellationToken cancellationToken);

    /// <summary>Asks the agent now, replaces its stored discovery when it answers, and audits the request.</summary>
    Task<DockerDiscoveryAttempt> DiscoverAsync(Guid agentId, Guid userId, CancellationToken cancellationToken);
}
