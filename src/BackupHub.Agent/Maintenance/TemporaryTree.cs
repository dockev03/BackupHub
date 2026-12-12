namespace BackupHub.Agent.Maintenance;

/// <summary>
/// Deletes a folder the agent filled with restored files (07b, restore test): restic restores the rights of the
/// snapshot, so a read-only file (Windows) or a folder without write right (Unix, when the agent does not run as root)
/// would stop a plain recursive delete. Rights are given back to the agent's account first.
/// </summary>
public static class TemporaryTree
{
    /// <returns>True when nothing is left (or nothing was there).</returns>
    public static bool TryDelete(string directory)
    {
        ArgumentNullException.ThrowIfNull(directory);
        if (!Directory.Exists(directory))
        {
            return !File.Exists(directory);
        }

        try
        {
            Directory.Delete(directory, recursive: true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Rights restored from the snapshot: give them back, then try again.
        }

        try
        {
            Unlock(new DirectoryInfo(directory));
            Directory.Delete(directory, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Reported by the caller.
        }

        return !Directory.Exists(directory);
    }

    private static void Unlock(DirectoryInfo directory)
    {
        if (directory.LinkTarget is not null)
        {
            return;
        }

        if (!OperatingSystem.IsWindows())
        {
            directory.UnixFileMode |= UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        }

        foreach (var entry in directory.EnumerateFileSystemInfos())
        {
            if (entry is DirectoryInfo child)
            {
                Unlock(child);
            }
            else if (OperatingSystem.IsWindows() && entry.LinkTarget is null)
            {
                entry.Attributes = FileAttributes.Normal;
            }
        }

        if (OperatingSystem.IsWindows())
        {
            directory.Attributes = FileAttributes.Directory;
        }
    }
}
