using System.Buffers;

namespace BackupHub.Domain.Jobs;

/// <summary>
/// Server-side checks of a job's sources and exclusions (DATA-MODEL.md, SECURITY.md S4). The agent checks the same
/// sources again against its local roots, with symbolic links resolved, before running: this side is lexical only.
/// A source must be canonical, as the agent prints its roots: absolute, no <c>.</c> or <c>..</c>, no empty segment, no
/// trailing separator (except a volume root). Windows paths are on a local drive (no UNC, <c>\\?\</c> or <c>\\.\</c>)
/// and compared without case; Linux paths are compared with case.
/// </summary>
public static class JobSourceRules
{
    public const int SourceMaxLength = 4096;
    public const int ExcludeMaxLength = 1024;

    private static readonly SearchValues<char> WindowsForbidden = SearchValues.Create("/:*?\"<>|");

    public static bool TryValidateSource(string? path, bool windows, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrEmpty(path) || path.Length > SourceMaxLength)
        {
            error = $"An absolute path of 1 to {SourceMaxLength} characters.";
            return false;
        }

        if (path.Any(char.IsControl))
        {
            error = "No control characters.";
            return false;
        }

        var valid = windows ? IsCanonicalWindows(path) : IsCanonicalLinux(path);
        if (!valid)
        {
            error = windows
                ? "A canonical absolute path on a local drive (C:\\Data): no '.', '..', empty segment or trailing separator."
                : "A canonical absolute path (/srv/data): no '.', '..', empty segment or trailing slash.";
        }

        return valid;
    }

    /// <summary>A restic <c>--exclude</c> pattern: 1 to <see cref="ExcludeMaxLength"/> characters, no control character.</summary>
    public static bool TryValidateExclude(string? pattern, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrEmpty(pattern) || pattern.Length > ExcludeMaxLength || pattern.Any(char.IsControl))
        {
            error = $"A pattern of 1 to {ExcludeMaxLength} characters, without control characters.";
            return false;
        }

        return true;
    }

    /// <summary>True when the (valid) source is one of the roots or below one of them, segment by segment.</summary>
    public static bool IsWithinRoots(string source, IEnumerable<string> roots, bool windows)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(roots);
        var comparison = windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var separator = windows ? '\\' : '/';
        foreach (var root in roots)
        {
            if (string.IsNullOrEmpty(root))
            {
                continue;
            }

            if (string.Equals(source, root, comparison))
            {
                return true;
            }

            var prefix = root[^1] == separator ? root : root + separator;
            if (source.StartsWith(prefix, comparison))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsCanonicalLinux(string path)
    {
        if (path[0] != '/')
        {
            return false;
        }

        if (path.Length == 1)
        {
            return true;
        }

        return path[1..].Split('/').All(segment => segment.Length > 0 && segment is not "." and not "..");
    }

    private static bool IsCanonicalWindows(string path)
    {
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\')
        {
            return false;
        }

        if (path.Length == 3)
        {
            return true;
        }

        // Windows strips trailing dots and spaces: such a name is not the one the agent would check.
        return path[3..].Split('\\').All(segment =>
            segment.Length > 0
            && segment is not "." and not ".."
            && segment[^1] is not '.' and not ' '
            && segment.AsSpan().IndexOfAny(WindowsForbidden) < 0);
    }
}
