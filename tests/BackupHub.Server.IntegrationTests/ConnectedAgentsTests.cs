using BackupHub.Infrastructure.Agents;

namespace BackupHub.Server.IntegrationTests;

/// <summary>The in-memory registry of open streams: one per agent, a newer one closes the previous one.</summary>
public sealed class ConnectedAgentsTests
{
    private readonly ConnectedAgents _registry = new(TimeProvider.System);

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
}
