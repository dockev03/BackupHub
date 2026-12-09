using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace BackupHub.Server.Agents;

/// <summary>
/// Aggregates the audit of the file browser (SECURITY.md S7): at most one entry per minute for the same user, agent,
/// directory and outcome, so paging through a directory or refreshing it does not flood the log. In memory: a restart
/// may write one entry twice. Bounded: past <see cref="MaxKeys"/> live keys, every consultation is written rather than
/// dropped.
/// </summary>
internal sealed class DirectoryBrowseAuditThrottle(TimeProvider timeProvider)
{
    internal const int MaxKeys = 10_000;
    internal static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly Dictionary<Key, DateTimeOffset> _lastWritten = [];
    private readonly Lock _lock = new();
    private DateTimeOffset _lastPurge = DateTimeOffset.MinValue;

    /// <summary>True when this consultation must be written; it then opens a new window for its key.</summary>
    public bool ShouldWrite(Guid tenantId, Guid userId, Guid agentId, string path, bool success)
    {
        ArgumentNullException.ThrowIfNull(path);
        // The path is kept as a hash: bounded memory whatever its length.
        var key = new Key(tenantId, userId, agentId, Hash(path), success);
        var now = timeProvider.GetUtcNow();
        lock (_lock)
        {
            if (now - _lastPurge >= Window || _lastWritten.Count >= MaxKeys)
            {
                Purge(now);
            }

            if (_lastWritten.TryGetValue(key, out var last) && now - last < Window)
            {
                return false;
            }

            if (_lastWritten.Count < MaxKeys || _lastWritten.ContainsKey(key))
            {
                _lastWritten[key] = now;
            }

            return true;
        }
    }

    internal int Count
    {
        get
        {
            lock (_lock)
            {
                return _lastWritten.Count;
            }
        }
    }

    private void Purge(DateTimeOffset now)
    {
        _lastPurge = now;
        foreach (var (key, last) in _lastWritten)
        {
            if (now - last >= Window)
            {
                _lastWritten.Remove(key);
            }
        }
    }

    private static UInt128 Hash(string path)
    {
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes(path), digest);
        return BinaryPrimitives.ReadUInt128LittleEndian(digest);
    }

    private readonly record struct Key(Guid TenantId, Guid UserId, Guid AgentId, UInt128 PathHash, bool Success);
}
