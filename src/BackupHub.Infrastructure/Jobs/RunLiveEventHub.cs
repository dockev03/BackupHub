using System.Threading.Channels;
using BackupHub.Application.Jobs;

namespace BackupHub.Infrastructure.Jobs;

/// <summary><see cref="IRunLiveEvents"/> in memory: one bounded channel per subscriber, filtered on its tenant before writing.</summary>
public sealed class RunLiveEventHub : IRunLiveEvents
{
    /// <summary>Events kept for a subscriber that does not read; older ones are dropped.</summary>
    public const int SubscriberCapacity = 64;

    private readonly Lock _lock = new();
    private Subscription[] _subscriptions = [];

    public int Count => Volatile.Read(ref _subscriptions).Length;

    public void Publish(RunLiveEvent runEvent)
    {
        ArgumentNullException.ThrowIfNull(runEvent);
        foreach (var subscription in Volatile.Read(ref _subscriptions))
        {
            if (subscription.TenantId == runEvent.TenantId)
            {
                subscription.Channel.Writer.TryWrite(runEvent);
            }
        }
    }

    public IRunLiveSubscription Subscribe(Guid tenantId)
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

    private sealed class Subscription(RunLiveEventHub owner, Guid tenantId) : IRunLiveSubscription
    {
        private int _disposed;

        public Guid TenantId { get; } = tenantId;

        public Channel<RunLiveEvent> Channel { get; } = System.Threading.Channels.Channel.CreateBounded<RunLiveEvent>(
            new BoundedChannelOptions(SubscriberCapacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false,
            });

        public ChannelReader<RunLiveEvent> Reader => Channel.Reader;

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
