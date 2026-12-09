using System.IO.Enumeration;

namespace BackupHub.Agent.Browsing;

/// <summary>
/// Paths never browsable, whatever the roots say (SECURITY.md S4): secrets of the system and the agent's own data. Set
/// in code, not in <c>agent.json</c>, so that nothing can disable them remotely. A segment may hold <c>*</c> or
/// <c>?</c>; a path matches when its first segments match the pattern, so everything below is excluded too.
/// </summary>
public sealed class BrowsingExclusions
{
    private readonly List<string[]> _patterns = [];

    public BrowsingExclusions(IEnumerable<string> patterns)
    {
        ArgumentNullException.ThrowIfNull(patterns);
        foreach (var pattern in patterns)
        {
            var segments = Segments(pattern);
            if (segments.Length > 0)
            {
                _patterns.Add(segments);
            }
        }
    }

    /// <summary>The fixed list of this operating system, plus the data directory of the agent (as configured and resolved).</summary>
    public static BrowsingExclusions Default(string dataDirectory)
    {
        var patterns = new List<string>(OperatingSystem.IsWindows() ? WindowsPatterns() : UnixPatterns);
        if (!string.IsNullOrEmpty(dataDirectory))
        {
            patterns.Add(dataDirectory);
            try
            {
                patterns.Add(NativePaths.Resolve(dataDirectory));
            }
            catch (BrowsingException)
            {
                // Not created yet: the configured path is enough.
            }
        }

        return new BrowsingExclusions(patterns);
    }

    public static IReadOnlyList<string> UnixPatterns { get; } =
    [
        "/etc/shadow",
        "/etc/shadow-",
        "/etc/gshadow",
        "/etc/gshadow-",
        "/etc/ssh/ssh_host_*",
        "/root/.ssh",
        "/home/*/.ssh",
    ];

    public static IReadOnlyList<string> WindowsPatterns()
    {
        var system = Environment.SystemDirectory;
        var drive = Path.GetPathRoot(system) ?? @"C:\";
        return
        [
            Path.Join(system, "config"),
            Path.Join(drive, "Users", "*", ".ssh"),
        ];
    }

    public bool IsExcluded(string path)
    {
        var segments = Segments(path);
        foreach (var pattern in _patterns)
        {
            if (Matches(pattern, segments))
            {
                return true;
            }
        }

        return false;
    }

    private static bool Matches(string[] pattern, string[] segments)
    {
        if (segments.Length < pattern.Length)
        {
            return false;
        }

        for (var i = 0; i < pattern.Length; i++)
        {
            if (!FileSystemName.MatchesSimpleExpression(pattern[i], segments[i], ignoreCase: OperatingSystem.IsWindows()))
            {
                return false;
            }
        }

        return true;
    }

    private static string[] Segments(string path) =>
        path.Split(OperatingSystem.IsWindows() ? ['\\', '/'] : ['/'], StringSplitOptions.RemoveEmptyEntries);
}
