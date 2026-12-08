using BackupHub.Agent.Configuration;
using BackupHub.Contracts.V1;
using Microsoft.Extensions.Options;

namespace BackupHub.Agent.Connection;

/// <summary>A mounted volume as the operating system reports it.</summary>
public readonly record struct MountedVolume(string MountPoint, long TotalBytes, long FreeBytes);

/// <summary>
/// The volumes reported in heartbeats: those holding the allowed roots and the data directory, the ones that matter
/// for backups, without duplicates and bounded as the server accepts them.
/// </summary>
public sealed class DiskUsageProbe(IOptions<AgentOptions> options)
{
    /// <summary>What the server accepts per heartbeat.</summary>
    public const int MaxDisks = 64;

    public IReadOnlyList<DiskUsage> Measure() =>
        Select([.. options.Value.AllowedRoots, options.Value.DataDirectory], MountedVolumes());

    /// <summary>For each path, the volume with the longest mount point containing it.</summary>
    public static IReadOnlyList<DiskUsage> Select(IEnumerable<string> paths, IEnumerable<MountedVolume> volumes)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(volumes);
        var byLength = volumes.OrderByDescending(v => v.MountPoint.Length).ToList();
        var result = new List<DiskUsage>();
        var seen = new HashSet<string>(PathComparer);
        foreach (var path in paths)
        {
            var volume = byLength.Cast<MountedVolume?>().FirstOrDefault(v => Contains(v!.Value.MountPoint, path));
            if (volume is not { } found || !seen.Add(found.MountPoint))
            {
                continue;
            }

            var total = (ulong)Math.Max(0, found.TotalBytes);
            result.Add(new DiskUsage
            {
                MountPoint = found.MountPoint,
                TotalBytes = total,
                FreeBytes = Math.Min(total, (ulong)Math.Max(0, found.FreeBytes)),
            });
            if (result.Count == MaxDisks)
            {
                break;
            }
        }

        return result;
    }

    private static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static bool Contains(string mountPoint, string path)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var root = Path.TrimEndingDirectorySeparator(mountPoint);
        var candidate = Path.TrimEndingDirectorySeparator(path);
        if (Path.EndsInDirectorySeparator(root))
        {
            // A file system root ("/" or "C:\") keeps its separator.
            return candidate.StartsWith(root, comparison);
        }

        return string.Equals(root, candidate, comparison)
            || candidate.StartsWith(root + Path.DirectorySeparatorChar, comparison);
    }

    private static IEnumerable<MountedVolume> MountedVolumes()
    {
        foreach (var drive in DriveInfo.GetDrives())
        {
            MountedVolume? volume;
            try
            {
                volume = drive.IsReady ? new MountedVolume(drive.RootDirectory.FullName, drive.TotalSize, drive.AvailableFreeSpace) : null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                volume = null;
            }

            if (volume is { } ready)
            {
                yield return ready;
            }
        }
    }
}
