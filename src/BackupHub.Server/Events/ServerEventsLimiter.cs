namespace BackupHub.Server.Events;

/// <summary>Counts the open browser event streams of each user, to bound what one account can hold open.</summary>
internal sealed class ServerEventsLimiter
{
    private readonly Dictionary<Guid, int> _open = [];
    private readonly Lock _lock = new();

    /// <summary>A lease to dispose when the stream ends, or null when the user already holds <paramref name="limit"/> streams.</summary>
    public IDisposable? TryAcquire(Guid userId, int limit)
    {
        lock (_lock)
        {
            _open.TryGetValue(userId, out var count);
            if (count >= limit)
            {
                return null;
            }

            _open[userId] = count + 1;
        }

        return new Lease(this, userId);
    }

    private void Release(Guid userId)
    {
        lock (_lock)
        {
            if (_open.TryGetValue(userId, out var count))
            {
                if (count <= 1)
                {
                    _open.Remove(userId);
                }
                else
                {
                    _open[userId] = count - 1;
                }
            }
        }
    }

    private sealed class Lease(ServerEventsLimiter owner, Guid userId) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.Release(userId);
            }
        }
    }
}
