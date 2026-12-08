using BackupHub.Application.Agents;
using BackupHub.Infrastructure.Agents;

namespace BackupHub.Server.IntegrationTests;

/// <summary>The fan-out of presence events: filtered on the subscriber's tenant, bounded, never blocking (S19).</summary>
public sealed class AgentEventHubTests
{
    private readonly AgentEventHub _hub = new();

    private static AgentPresenceEvent Event(Guid tenantId, AgentPresenceState state = AgentPresenceState.Online) =>
        new(tenantId, Guid.NewGuid(), state, DateTimeOffset.UtcNow);

    [Fact]
    public void Subscriber_ReceivesTheEventsOfItsTenantOnly()
    {
        var tenant = Guid.NewGuid();
        var other = Guid.NewGuid();
        using var subscription = _hub.Subscribe(tenant);
        using var otherSubscription = _hub.Subscribe(other);
        var mine = Event(tenant);

        _hub.Publish(Event(other));
        _hub.Publish(mine);

        subscription.Reader.TryRead(out var received).Should().BeTrue();
        received.Should().Be(mine);
        subscription.Reader.TryRead(out _).Should().BeFalse();
        otherSubscription.Reader.TryRead(out var theirs).Should().BeTrue();
        theirs!.TenantId.Should().Be(other);
    }

    [Fact]
    public void SlowSubscriber_KeepsTheNewestEventsWithoutBlocking()
    {
        var tenant = Guid.NewGuid();
        using var subscription = _hub.Subscribe(tenant);
        var published = Enumerable.Range(0, AgentEventHub.SubscriberCapacity + 10).Select(_ => Event(tenant)).ToList();

        published.ForEach(_hub.Publish);

        var received = new List<AgentPresenceEvent>();
        while (subscription.Reader.TryRead(out var presenceEvent))
        {
            received.Add(presenceEvent);
        }

        received.Should().Equal(published.TakeLast(AgentEventHub.SubscriberCapacity));
    }

    [Fact]
    public void Dispose_UnsubscribesAndCompletesTheReader()
    {
        var tenant = Guid.NewGuid();
        var subscription = _hub.Subscribe(tenant);
        _hub.Count.Should().Be(1);

        subscription.Dispose();
        subscription.Dispose();
        _hub.Publish(Event(tenant));

        _hub.Count.Should().Be(0);
        subscription.Reader.Completion.IsCompleted.Should().BeTrue();
    }

    [Fact]
    public void Subscribe_WithoutTenant_IsRefused()
    {
        var act = () => _hub.Subscribe(Guid.Empty);

        act.Should().Throw<ArgumentException>();
    }
}
