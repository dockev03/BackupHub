using BackupHub.Application.Agents;

namespace BackupHub.Infrastructure.Agents;

/// <summary>
/// <see cref="IConnectedAgents"/> in memory. A lock keeps "replace and close the previous stream" atomic and the
/// presence events in order; the critical sections are a few dictionary operations and non-blocking publications.
/// </summary>
public sealed class ConnectedAgents(TimeProvider timeProvider, IAgentEvents events) : IConnectedAgents
{
    private readonly Dictionary<Guid, Connection> _connections = [];
    private readonly Lock _lock = new();

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _connections.Count;
            }
        }
    }

    public IAgentConnection Register(Guid agentId, Guid tenantId)
    {
        var now = timeProvider.GetUtcNow();
        var connection = new Connection(this, agentId, tenantId, now);
        Connection? previous;
        lock (_lock)
        {
            _connections.TryGetValue(agentId, out previous);
            _connections[agentId] = connection;
            if (previous is null)
            {
                // A replaced stream keeps the agent online: no event.
                events.Publish(new AgentPresenceEvent(tenantId, agentId, AgentPresenceState.Online, now));
            }
        }

        previous?.Close(AgentStreamCloseReason.Replaced);
        return connection;
    }

    public bool IsConnected(Guid agentId)
    {
        lock (_lock)
        {
            return _connections.ContainsKey(agentId);
        }
    }

    public bool Close(Guid agentId, AgentStreamCloseReason reason)
    {
        Connection? current;
        lock (_lock)
        {
            _connections.TryGetValue(agentId, out current);
        }

        current?.Close(reason);
        return current is not null;
    }

    private void Remove(Connection connection)
    {
        lock (_lock)
        {
            // A replaced stream ending late must not remove its successor.
            if (_connections.TryGetValue(connection.AgentId, out var current) && ReferenceEquals(current, connection))
            {
                _connections.Remove(connection.AgentId);
                events.Publish(new AgentPresenceEvent(connection.TenantId, connection.AgentId, AgentPresenceState.Offline, timeProvider.GetUtcNow()));
            }
        }
    }

    private sealed class Connection : IAgentConnection
    {
        private readonly ConnectedAgents _owner;
        private readonly CancellationTokenSource _closed = new();
        private int _disposed;
        private int _closeReason = -1;

        public Connection(ConnectedAgents owner, Guid agentId, Guid tenantId, DateTimeOffset connectedAt)
        {
            _owner = owner;
            AgentId = agentId;
            TenantId = tenantId;
            ConnectedAt = connectedAt;
            // Read once: the token stays usable after the source is disposed.
            Closed = _closed.Token;
        }

        public Guid AgentId { get; }

        public Guid TenantId { get; }

        public DateTimeOffset ConnectedAt { get; }

        public CancellationToken Closed { get; }

        public AgentStreamCloseReason? CloseReason
        {
            get
            {
                var reason = Volatile.Read(ref _closeReason);
                return reason < 0 ? null : (AgentStreamCloseReason)reason;
            }
        }

        public void Close(AgentStreamCloseReason reason)
        {
            // The first reason wins; it is set before the token fires so the stream reads it.
            Interlocked.CompareExchange(ref _closeReason, (int)reason, -1);
            try
            {
                _closed.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already ended.
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1)
            {
                return;
            }

            _owner.Remove(this);
            _closed.Dispose();
        }
    }
}
