using System.Threading.Channels;
using BackupHub.Application.Agents;

namespace BackupHub.Infrastructure.Agents;

/// <summary>
/// <see cref="IAgentEvents"/> in memory: one bounded channel per subscriber, filtered on its tenant before writing.
/// </summary>
public sealed class AgentEventHub : IAgentEvents
{
    /// <summary>Events kept for a subscriber that does not read; older ones are dropped.</summary>
    public const int SubscriberCapacity = 64;

    private readonly Lock _lock = new();
    private Subscription[] _subscriptions = [];

    /// <summary>Number of open subscriptions, all tenants together.</summary>
    public int Count => Volatile.Read(ref _subscriptions).Length;

    public void Publish(AgentPresenceEvent presenceEvent)
    {
        ArgumentNullException.ThrowIfNull(presenceEvent);
        foreach (var subscription in Volatile.Read(ref _subscriptions))
        {
            if (subscription.TenantId == presenceEvent.TenantId)
            {
                // Bounded with DropOldest: never blocks, never fails while the channel is open.
                subscription.Channel.Writer.TryWrite(presenceEvent);
            }
        }
    }

    public IAgentEventSubscription Subscribe(Guid tenantId)
    {
        if (tenantId == Guid.Empty)
        {
            throw new ArgumentException("A subscription needs a tenant.", nameof(tenantId));
        }

        var subscription = new Subscription(this, tenantId);
        lock (_lock)
        {
            _subscriptions = [.. _subscriptions, subscription];
        }

        return subscription;
    }

    private void Remove(Subscription subscription)
    {
        lock (_lock)
        {
            _subscriptions = [.. _subscriptions.Where(s => !ReferenceEquals(s, subscription))];
        }
    }

    private sealed class Subscription(AgentEventHub owner, Guid tenantId) : IAgentEventSubscription
    {
        private int _disposed;

        public Guid TenantId { get; } = tenantId;

        public Channel<AgentPresenceEvent> Channel { get; } = System.Threading.Channels.Channel.CreateBounded<AgentPresenceEvent>(
            new BoundedChannelOptions(SubscriberCapacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false,
            });

        public ChannelReader<AgentPresenceEvent> Reader => Channel.Reader;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1)
            {
                return;
            }

            owner.Remove(this);
            Channel.Writer.TryComplete();
        }
    }
}
