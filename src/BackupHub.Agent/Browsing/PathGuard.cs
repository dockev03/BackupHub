using BackupHub.Contracts.V1;

namespace BackupHub.Agent.Browsing;

/// <summary>
/// Decides whether a path asked by the server may be listed (SECURITY.md S4). The path must be absolute and already
/// canonical (no <c>.</c>, <c>..</c>, doubled separator, UNC or device path, alternate stream...), under a root of
/// <c>agent.json</c> as written, and still under a root once every link and junction is resolved by the system;
/// neither form may be excluded. Case matters on Linux, not on Windows.
/// </summary>
public sealed class PathGuard
{
    public const int MaxPathLength = 4096;

    private static readonly StringComparison Comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static readonly HashSet<string> WindowsDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³",
    };

    public PathGuard(IEnumerable<string> roots, BrowsingExclusions exclusions)
    {
        ArgumentNullException.ThrowIfNull(roots);
        Roots = [.. roots];
        Exclusions = exclusions ?? throw new ArgumentNullException(nameof(exclusions));
    }

    /// <summary>The roots as written in <c>agent.json</c>, in the order given there.</summary>
    public IReadOnlyList<string> Roots { get; }

    public BrowsingExclusions Exclusions { get; }

    /// <summary>The path as asked (<see cref="ResolvedDirectory.Path"/>) and the directory the system really lists.</summary>
    /// <exception cref="BrowsingException">Malformed, outside the roots, excluded, missing or not a directory.</exception>
    public ResolvedDirectory Resolve(string path)
    {
        var real = ResolveInside(path);
        if (!Directory.Exists(real))
        {
            throw new BrowsingException(ResponseStatus.ErrorInvalid, "Not a directory.");
        }

        return new ResolvedDirectory(path, real);
    }

    /// <summary>
    /// A backup source (file or directory): the same rules as <see cref="Resolve"/>, checked again by the agent with
    /// links resolved right before restic runs, whatever the server validated (SECURITY.md S4).
    /// </summary>
    /// <returns>The path once links are resolved.</returns>
    /// <exception cref="BrowsingException">Malformed, outside the roots, excluded or missing.</exception>
    public string ResolveSource(string path)
    {
        var real = ResolveInside(path);
        if (!File.Exists(real) && !Directory.Exists(real))
        {
            throw new BrowsingException(ResponseStatus.ErrorNotFound, "Not found.");
        }

        return real;
    }

    private string ResolveInside(string path)
    {
        CheckSyntax(path);
        if (!Roots.Any(root => IsSameOrUnder(path, root)))
        {
            throw Forbidden();
        }

        if (Exclusions.IsExcluded(path))
        {
            throw Forbidden();
        }

        var real = NativePaths.Resolve(path);
        if (!RealRoots().Any(root => IsSameOrUnder(real, root)) || Exclusions.IsExcluded(real))
        {
            throw Forbidden();
        }

        return real;
    }

    /// <summary>Same path or below it, on a segment boundary: <c>/data2</c> is not under <c>/data</c>.</summary>
    public static bool IsSameOrUnder(string path, string root)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(root);
        var trimmedPath = Path.TrimEndingDirectorySeparator(path);
        var trimmedRoot = Path.TrimEndingDirectorySeparator(root);
        if (string.Equals(trimmedPath, trimmedRoot, Comparison))
        {
            return true;
        }

        var prefix = Path.EndsInDirectorySeparator(trimmedRoot) ? trimmedRoot : trimmedRoot + Path.DirectorySeparatorChar;
        return trimmedPath.StartsWith(prefix, Comparison);
    }

    private IEnumerable<string> RealRoots()
    {
        foreach (var root in Roots)
        {
            string real;
            try
            {
                real = NativePaths.Resolve(root);
            }
            catch (BrowsingException)
            {
                // A missing or unreachable root contains nothing.
                continue;
            }

            yield return real;
        }
    }

    private static void CheckSyntax(string path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > MaxPathLength || path.Contains('\0', StringComparison.Ordinal))
        {
            throw Invalid();
        }

        if (OperatingSystem.IsWindows())
        {
            CheckWindowsSyntax(path);
        }

        if (!Path.IsPathFullyQualified(path))
        {
            throw Invalid();
        }

        // Canonical already: GetFullPath must not change it (no '.', '..', doubled separator, '/' on Windows...).
        if (!string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)), Path.TrimEndingDirectorySeparator(path), StringComparison.Ordinal))
        {
            throw Invalid();
        }
    }

    private static void CheckWindowsSyntax(string path)
    {
        // UNC (\\server\share), \\?\ and \\.\ device paths: only local drives are browsable.
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal)
            || path.StartsWith(@"\/", StringComparison.Ordinal) || path.StartsWith(@"/\", StringComparison.Ordinal))
        {
            throw Invalid();
        }

        // A colon past the drive names an alternate data stream.
        if ((path.Length > 2 && path.IndexOf(':', 2) >= 0) || path.IndexOfAny(['*', '?', '"', '<', '>', '|']) >= 0)
        {
            throw Invalid();
        }

        foreach (var segment in path.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries).Skip(1))
        {
            // Windows drops trailing dots and spaces, and maps device names anywhere: both alias another path.
            if (segment.EndsWith('.') || segment.EndsWith(' ') || segment.Any(char.IsControl)
                || WindowsDeviceNames.Contains(segment.Split('.')[0].TrimEnd(' ')))
            {
                throw Invalid();
            }
        }
    }

    private static BrowsingException Invalid() => new(ResponseStatus.ErrorInvalid, "Invalid path: absolute and canonical paths only.");

    private static BrowsingException Forbidden() => new(ResponseStatus.ErrorForbiddenPath, "Path outside the allowed roots.");
}

/// <param name="Path">The path as asked, under a root of agent.json.</param>
/// <param name="RealPath">The directory once links are resolved, the one actually listed.</param>
public sealed record ResolvedDirectory(string Path, string RealPath);
