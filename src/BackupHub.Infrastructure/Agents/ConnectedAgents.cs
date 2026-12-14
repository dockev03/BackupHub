using System.Collections.Concurrent;
using System.Threading.Channels;
using BackupHub.Application.Agents;
using Microsoft.Extensions.Options;

namespace BackupHub.Infrastructure.Agents;

/// <summary>
/// <see cref="IConnectedAgents"/> in memory. A lock keeps "replace and close the previous stream" atomic and the
/// presence events in order; the critical sections are a few dictionary operations and non-blocking publications.
/// Also <see cref="IAgentCommands"/>: each stream has a bounded send queue and its waiting requests, keyed by a
/// correlation id the server generates; they fail on timeout or when the stream ends. And
/// <see cref="IAgentSecretGrants"/>: a waiting destination test is the agent's only right to that destination's secrets.
/// </summary>
public sealed class ConnectedAgents(TimeProvider timeProvider, IAgentEvents events, IOptions<AgentsOptions> options) : IConnectedAgents, IAgentCommands, IAgentSecretGrants
{
    /// <summary>Requests waiting for an answer on one stream, queued or sent; beyond, <see cref="AgentCommandFailure.QueueFull"/>.</summary>
    internal const int MaxPendingPerStream = 32;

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

    public Task<AgentCommandResult> ListDirectoryAsync(Guid tenantId, Guid agentId, ListDirectoryRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return SendAsync(tenantId, agentId, request, cancellationToken);
    }

    public Task<AgentCommandResult> TestDestinationAsync(Guid tenantId, Guid agentId, TestDestinationRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return SendAsync(tenantId, agentId, request, cancellationToken);
    }

    public Task<AgentCommandResult> RunJobNowAsync(Guid tenantId, Guid agentId, RunJobNowRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return SendAsync(tenantId, agentId, request, cancellationToken);
    }

    public Task<AgentCommandResult> CancelRunAsync(Guid tenantId, Guid agentId, CancelRunRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return SendAsync(tenantId, agentId, request, cancellationToken);
    }

    public Task<AgentCommandResult> SyncScheduleAsync(Guid tenantId, Guid agentId, SyncScheduleRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return SendAsync(tenantId, agentId, request, cancellationToken);
    }

    public Task<AgentCommandResult> GetRepositoryStatsAsync(Guid tenantId, Guid agentId, GetRepositoryStatsRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return SendAsync(tenantId, agentId, request, cancellationToken);
    }

    public Task<AgentCommandResult> DiscoverDockerAsync(Guid tenantId, Guid agentId, DiscoverDockerRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return SendAsync(tenantId, agentId, request, cancellationToken);
    }

    public Task<AgentCommandResult> RestoreDatabaseAsync(Guid tenantId, Guid agentId, RestoreDatabaseRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return SendAsync(tenantId, agentId, request, cancellationToken);
    }

    public Task<AgentCommandResult> RestoreFilesAsync(Guid tenantId, Guid agentId, RestoreFilesRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return SendAsync(tenantId, agentId, request, cancellationToken);
    }

    public Task<AgentCommandResult> ReadSnapshotsAsync(Guid tenantId, Guid agentId, AgentRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request is not (ListSnapshotsRequest or ListSnapshotDirectoryRequest or DiffSnapshotsRequest))
        {
            throw new ArgumentException("Not a snapshot reading.", nameof(request));
        }

        return SendAsync(tenantId, agentId, request, cancellationToken);
    }

    public Task<AgentCommandResult> StartMaintenanceAsync(Guid tenantId, Guid agentId, AgentRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request is not (CheckRepositoryRequest or VerifyRestoreRequest or ForgetSnapshotsRequest))
        {
            throw new ArgumentException("Not a maintenance operation.", nameof(request));
        }

        return SendAsync(tenantId, agentId, request, cancellationToken);
    }

    public Task<AgentCommandResult> UpdateAgentAsync(Guid tenantId, Guid agentId, UpdateAgentRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return SendAsync(tenantId, agentId, request, cancellationToken);
    }

    public bool TryConsumeDestinationGrant(Guid agentId, string correlationId, Guid destinationId)
    {
        ArgumentNullException.ThrowIfNull(correlationId);
        Connection? connection;
        lock (_lock)
        {
            _connections.TryGetValue(agentId, out connection);
        }

        // Only the agent's current stream holds grants: a replaced or ended stream failed its requests already.
        return connection is not null && connection.TryConsumeGrant(correlationId, destinationId);
    }

    private Task<AgentCommandResult> SendAsync(Guid tenantId, Guid agentId, AgentRequest request, CancellationToken cancellationToken)
    {
        Connection? connection;
        lock (_lock)
        {
            _connections.TryGetValue(agentId, out connection);
        }

        var timeout = request switch
        {
            TestDestinationRequest => options.Value.DestinationTestTimeout,
            GetRepositoryStatsRequest => options.Value.RepositoryStatsTimeout,
            DiscoverDockerRequest => options.Value.DockerDiscoveryTimeout,
            ListSnapshotsRequest or ListSnapshotDirectoryRequest or DiffSnapshotsRequest => options.Value.SnapshotCommandTimeout,
            _ => options.Value.CommandTimeout,
        };
        // Another tenant's agent is not reachable, even by id (S19).
        return connection is null || connection.TenantId != tenantId
            ? Task.FromResult(AgentCommandResult.Failed(AgentCommandFailure.Offline))
            : connection.SendAsync(request, timeout, timeProvider, cancellationToken);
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
        private readonly ConcurrentDictionary<string, Pending> _pending = new(StringComparer.Ordinal);
        private readonly Channel<OutgoingAgentRequest> _outbox = Channel.CreateBounded<OutgoingAgentRequest>(
            new BoundedChannelOptions(MaxPendingPerStream) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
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

        public ChannelReader<OutgoingAgentRequest> Outbox => _outbox.Reader;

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

        public async Task<AgentCommandResult> SendAsync(AgentRequest request, TimeSpan timeout, TimeProvider timeProvider, CancellationToken cancellationToken)
        {
            if (_pending.Count >= MaxPendingPerStream)
            {
                return AgentCommandResult.Failed(AgentCommandFailure.QueueFull);
            }

            var correlationId = Guid.NewGuid().ToString("N");
            var pending = new Pending(request);
            _pending[correlationId] = pending;
            try
            {
                // Checked after the request is visible: Dispose either sees it (and fails it) or ran before.
                if (Volatile.Read(ref _disposed) == 1)
                {
                    return AgentCommandResult.Failed(AgentCommandFailure.Disconnected);
                }

                if (!_outbox.Writer.TryWrite(new OutgoingAgentRequest(correlationId, request)))
                {
                    return AgentCommandResult.Failed(Volatile.Read(ref _disposed) == 1 ? AgentCommandFailure.Disconnected : AgentCommandFailure.QueueFull);
                }

                using var timer = new CancellationTokenSource(timeout, timeProvider);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);
                try
                {
                    return await pending.Answer.Task.WaitAsync(linked.Token);
                }
                catch (OperationCanceledException) when (timer.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    return AgentCommandResult.Failed(AgentCommandFailure.TimedOut);
                }
            }
            finally
            {
                // Late answers find nothing and are dropped.
                _pending.TryRemove(correlationId, out _);
            }
        }

        public bool TryComplete(string correlationId, AgentReply reply)
        {
            ArgumentNullException.ThrowIfNull(reply);
            if (!_pending.TryRemove(correlationId, out var pending))
            {
                return false;
            }

            pending.Answer.TrySetResult(reply.Answers(pending.Request)
                ? AgentCommandResult.Answered(reply)
                : AgentCommandResult.Failed(AgentCommandFailure.InvalidResponse));
            return true;
        }

        public bool TryConsumeGrant(string correlationId, Guid destinationId) =>
            _pending.TryGetValue(correlationId, out var pending)
            && pending.Request is TestDestinationRequest test
            && test.DestinationId == destinationId
            && pending.TryConsumeGrant();

        public bool TryReject(string correlationId)
        {
            if (!_pending.TryRemove(correlationId, out var pending))
            {
                return false;
            }

            pending.Answer.TrySetResult(AgentCommandResult.Failed(AgentCommandFailure.InvalidResponse));
            return true;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1)
            {
                return;
            }

            _owner.Remove(this);
            _outbox.Writer.TryComplete();
            foreach (var correlationId in _pending.Keys)
            {
                if (_pending.TryRemove(correlationId, out var pending))
                {
                    pending.Answer.TrySetResult(AgentCommandResult.Failed(AgentCommandFailure.Disconnected));
                }
            }

            _closed.Dispose();
        }
    }

    private sealed class Pending(AgentRequest request)
    {
        private int _grantUsed;

        public AgentRequest Request { get; } = request;

        /// <summary>True the first time only.</summary>
        public bool TryConsumeGrant() => Interlocked.Exchange(ref _grantUsed, 1) == 0;

        public TaskCompletionSource<AgentCommandResult> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
