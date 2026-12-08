using BackupHub.Application.Agents;

namespace BackupHub.Infrastructure.Agents;

/// <summary>
/// <see cref="IConnectedAgents"/> in memory. A lock keeps "replace and close the previous stream" atomic; the
/// critical sections are a few dictionary operations.
/// </summary>
public sealed class ConnectedAgents(TimeProvider timeProvider) : IConnectedAgents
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
        var connection = new Connection(this, agentId, tenantId, timeProvider.GetUtcNow());
        Connection? previous;
        lock (_lock)
        {
            _connections.TryGetValue(agentId, out previous);
            _connections[agentId] = connection;
        }

        previous?.Close();
        return connection;
    }

    public bool IsConnected(Guid agentId)
    {
        lock (_lock)
        {
            return _connections.ContainsKey(agentId);
        }
    }

    private void Remove(Connection connection)
    {
        lock (_lock)
        {
            // A replaced stream ending late must not remove its successor.
            if (_connections.TryGetValue(connection.AgentId, out var current) && ReferenceEquals(current, connection))
            {
                _connections.Remove(connection.AgentId);
            }
        }
    }

    private sealed class Connection : IAgentConnection
    {
        private readonly ConnectedAgents _owner;
        private readonly CancellationTokenSource _closed = new();
        private int _disposed;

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

        public void Close()
        {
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
