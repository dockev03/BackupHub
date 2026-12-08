namespace BackupHub.Domain.Agents;

/// <summary>Usage of one disk as reported by a <c>Heartbeat</c>. Validated and bounded; not stored in this phase.</summary>
public sealed record DiskUsage
{
    /// <summary>Upper bound of the disks accepted in one heartbeat.</summary>
    public const int MaxPerHeartbeat = 64;

    public const int MountPointMaxLength = 4096;

    private DiskUsage(string mountPoint, ulong totalBytes, ulong freeBytes)
    {
        MountPoint = mountPoint;
        TotalBytes = totalBytes;
        FreeBytes = freeBytes;
    }

    public string MountPoint { get; }

    public ulong TotalBytes { get; }

    public ulong FreeBytes { get; }

    /// <summary>Returns null when the values cannot describe a disk (empty or overlong mount point, free above total).</summary>
    public static DiskUsage? TryCreate(string? mountPoint, ulong totalBytes, ulong freeBytes)
    {
        if (string.IsNullOrWhiteSpace(mountPoint) || mountPoint.Length > MountPointMaxLength || mountPoint.Any(char.IsControl))
        {
            return null;
        }

        return freeBytes > totalBytes ? null : new DiskUsage(mountPoint, totalBytes, freeBytes);
    }
}
