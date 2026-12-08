using System.Threading.Channels;

namespace BackupHub.Application.Agents;

public enum AgentPresenceState
{
    Online,
    Offline,
    Revoked,
}

/// <summary>
/// A change of an agent's presence. <see cref="TenantId"/> comes from the agent's certificate or its row, never from
/// a request (S19); it decides who receives the event and is not sent to the browser.
/// </summary>
public sealed record AgentPresenceEvent(Guid TenantId, Guid AgentId, AgentPresenceState State, DateTimeOffset At);

/// <summary>
/// In-memory fan-out of the presence events to the browser streams. A subscription belongs to one tenant from the
/// start: the events of the other tenants never reach it.
/// </summary>
public interface IAgentEvents
{
    /// <summary>Never blocks: a subscriber that falls behind loses its oldest events.</summary>
    void Publish(AgentPresenceEvent presenceEvent);

    IAgentEventSubscription Subscribe(Guid tenantId);
}

/// <summary>Dispose to unsubscribe.</summary>
public interface IAgentEventSubscription : IDisposable
{
    ChannelReader<AgentPresenceEvent> Reader { get; }
}
