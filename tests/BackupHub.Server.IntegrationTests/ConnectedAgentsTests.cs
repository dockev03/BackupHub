using BackupHub.Application.Agents;
using BackupHub.Infrastructure.Agents;
using Microsoft.Extensions.Options;

namespace BackupHub.Server.IntegrationTests;

/// <summary>
/// The in-memory registry of open streams: one per agent, a newer one closes the previous one, a revocation closes it
/// with its reason; online and offline events on the first stream and the last one only.
/// </summary>
public sealed class ConnectedAgentsTests
{
    private readonly AgentEventHub _events = new();
    private readonly ConnectedAgents _registry;

    public ConnectedAgentsTests()
    {
        _registry = new ConnectedAgents(TimeProvider.System, _events, Options.Create(new AgentsOptions()));
    }

    private static List<AgentPresenceEvent> Drain(IAgentEventSubscription subscription)
    {
        var received = new List<AgentPresenceEvent>();
        while (subscription.Reader.TryRead(out var presenceEvent))
        {
            received.Add(presenceEvent);
        }

        return received;
    }

    [Fact]
    public void Register_MarksTheAgentConnectedUntilDisposed()
    {
        var agentId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();

        var connection = _registry.Register(agentId, tenantId);

        _registry.IsConnected(agentId).Should().BeTrue();
        _registry.Count.Should().Be(1);
        connection.AgentId.Should().Be(agentId);
        connection.TenantId.Should().Be(tenantId);
        connection.Closed.IsCancellationRequested.Should().BeFalse();

        connection.Dispose();

        _registry.IsConnected(agentId).Should().BeFalse();
        _registry.Count.Should().Be(0);
    }

    [Fact]
    public void Register_Again_ClosesThePreviousStreamWhichCannotRemoveItsSuccessor()
    {
        var agentId = Guid.NewGuid();
        var first = _registry.Register(agentId, Guid.NewGuid());

        var second = _registry.Register(agentId, Guid.NewGuid());

        first.Closed.IsCancellationRequested.Should().BeTrue();
        second.Closed.IsCancellationRequested.Should().BeFalse();
        first.Dispose();
        _registry.IsConnected(agentId).Should().BeTrue();
        _registry.Count.Should().Be(1);
        second.Dispose();
        _registry.IsConnected(agentId).Should().BeFalse();
    }

    [Fact]
    public void Agents_AreIndependent()
    {
        using var first = _registry.Register(Guid.NewGuid(), Guid.NewGuid());
        using var second = _registry.Register(Guid.NewGuid(), Guid.NewGuid());

        first.Closed.IsCancellationRequested.Should().BeFalse();
        _registry.Count.Should().Be(2);
    }

    [Fact]
    public async Task ConcurrentRegistrations_LeaveExactlyOneOpenStream()
    {
        var agentId = Guid.NewGuid();
        var connections = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => Task.Run(() => _registry.Register(agentId, Guid.NewGuid()), TestContext.Current.CancellationToken)));

        connections.Count(c => !c.Closed.IsCancellationRequested).Should().Be(1);
        _registry.Count.Should().Be(1);
        foreach (var connection in connections)
        {
            connection.Dispose();
        }

        _registry.IsConnected(agentId).Should().BeFalse();
    }

    [Fact]
    public void Dispose_Twice_IsHarmless()
    {
        var connection = _registry.Register(Guid.NewGuid(), Guid.NewGuid());
        connection.Dispose();

        var act = connection.Dispose;

        act.Should().NotThrow();
    }

    [Fact]
    public void Events_OnlineOnTheFirstStreamAndOfflineWhenTheLastOneEnds()
    {
        var agentId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        using var subscription = _events.Subscribe(tenantId);

        var first = _registry.Register(agentId, tenantId);
        var second = _registry.Register(agentId, tenantId);
        first.Dispose();

        Drain(subscription).Select(e => (e.AgentId, e.State)).Should().Equal((agentId, AgentPresenceState.Online));

        second.Dispose();

        var offline = Drain(subscription).Should().ContainSingle().Subject;
        offline.State.Should().Be(AgentPresenceState.Offline);
        offline.TenantId.Should().Be(tenantId);
    }

    [Fact]
    public void Close_EndsTheStreamWithItsReason()
    {
        var agentId = Guid.NewGuid();
        using var connection = _registry.Register(agentId, Guid.NewGuid());
        connection.CloseReason.Should().BeNull();

        _registry.Close(agentId, AgentStreamCloseReason.Revoked).Should().BeTrue();

        connection.Closed.IsCancellationRequested.Should().BeTrue();
        connection.CloseReason.Should().Be(AgentStreamCloseReason.Revoked);
        _registry.Close(Guid.NewGuid(), AgentStreamCloseReason.Revoked).Should().BeFalse();
    }

    [Fact]
    public void Replaced_KeepsTheReplacedReason()
    {
        var agentId = Guid.NewGuid();
        using var first = _registry.Register(agentId, Guid.NewGuid());
        using var second = _registry.Register(agentId, Guid.NewGuid());

        first.CloseReason.Should().Be(AgentStreamCloseReason.Replaced);
        second.CloseReason.Should().BeNull();
    }
}
