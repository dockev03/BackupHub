namespace BackupHub.Domain.Jobs;

/// <summary>
/// One measure of a repository (F13, DATA-MODEL.md): what it takes on its destination (<c>restic stats --mode
/// raw-data</c>) and the quota of the destination's account (<c>rclone about</c>), when the backend reports it. Google
/// Drive reports the whole account, Gmail and Photos included: what the Google console shows.
/// </summary>
public sealed class RepositoryStats
{
    private RepositoryStats()
    {
    }

    public Guid Id { get; private init; }

    public Guid TenantId { get; private init; }

    public Guid RepositoryId { get; private init; }

    public DateTimeOffset CollectedAt { get; private init; }

    /// <summary>Bytes the repository takes on the destination (compressed, deduplicated).</summary>
    public long StoredBytes { get; private init; }

    /// <summary>The same data before compression.</summary>
    public long UncompressedBytes { get; private init; }

    public long SnapshotCount { get; private init; }

    public long? QuotaTotalBytes { get; private init; }

    public long? QuotaUsedBytes { get; private init; }

    public long? QuotaFreeBytes { get; private init; }

    public long? QuotaTrashedBytes { get; private init; }

    /// <summary>The figures of an agent, refused when one does not fit a 64-bit signed integer (a faulty agent).</summary>
    public static RepositoryStats? TryCreate(
        Guid id,
        Guid repositoryId,
        DateTimeOffset collectedAt,
        ulong storedBytes,
        ulong uncompressedBytes,
        ulong snapshotCount,
        ulong? quotaTotalBytes,
        ulong? quotaUsedBytes,
        ulong? quotaFreeBytes,
        ulong? quotaTrashedBytes)
    {
        ulong?[] all = [storedBytes, uncompressedBytes, snapshotCount, quotaTotalBytes, quotaUsedBytes, quotaFreeBytes, quotaTrashedBytes];
        if (all.Any(value => value > long.MaxValue))
        {
            return null;
        }

        return new RepositoryStats
        {
            Id = id,
            RepositoryId = repositoryId,
            CollectedAt = collectedAt.ToUniversalTime(),
            StoredBytes = (long)storedBytes,
            UncompressedBytes = (long)uncompressedBytes,
            SnapshotCount = (long)snapshotCount,
            QuotaTotalBytes = (long?)quotaTotalBytes,
            QuotaUsedBytes = (long?)quotaUsedBytes,
            QuotaFreeBytes = (long?)quotaFreeBytes,
            QuotaTrashedBytes = (long?)quotaTrashedBytes,
        };
    }

    /// <summary>
    /// Share of the quota in use, 0 to 100, from the used and total figures; null when the backend reports no total.
    /// </summary>
    public static double? UsedPercent(long? usedBytes, long? totalBytes) =>
        usedBytes is { } used && totalBytes is > 0 and var total ? Math.Clamp(used * 100d / total, 0, 100) : null;
}
