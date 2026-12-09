using System.Diagnostics;
using BackupHub.Agent.Browsing;

namespace BackupHub.Agent.Tests.Browsing;

/// <summary>
/// A real temporary tree for the browsing tests: <c>root</c> is the only allowed root, <c>outside</c> a sibling the
/// agent must never list, <c>root2</c> a sibling sharing its prefix.
/// </summary>
internal sealed class BrowsingTree : IDisposable
{
    private readonly DirectoryInfo _base = Directory.CreateTempSubdirectory("bh-browse-");

    public BrowsingTree()
    {
        Root = Dir("root");
        Outside = Dir("outside");
        PrefixSibling = Dir("root2");
        File.WriteAllText(Path.Join(Outside, "secret.txt"), "outside");
    }

    public string Base => _base.FullName;

    public string Root { get; }

    public string Outside { get; }

    public string PrefixSibling { get; }

    /// <summary>Creates a directory below the base (parts relative to it) and returns its path.</summary>
    public string Dir(params string[] parts)
    {
        var path = Path.Join([Base, .. parts]);
        Directory.CreateDirectory(path);
        return path;
    }

    public string FileAt(string content, params string[] parts)
    {
        var path = Path.Join([Base, .. parts]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    public PathGuard Guard(params string[] exclusionPatterns) => new([Root], new BrowsingExclusions(exclusionPatterns));

    public DirectoryLister Lister(params string[] exclusionPatterns) => new(Guard(exclusionPatterns));

    /// <summary>A directory junction (Windows only), made by the shell as no .NET API creates one.</summary>
    public static void Junction(string link, string target)
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, target])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        process.WaitForExit();
        process.ExitCode.Should().Be(0, "mklink /J must create the junction");
    }

    public void Dispose()
    {
        try
        {
            Restore(_base);
            _base.Delete(recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Best effort: a temporary directory.
        }
    }

    private static void Restore(DirectoryInfo directory)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        foreach (var entry in directory.EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
        {
            if (entry.LinkTarget is null)
            {
                entry.UnixFileMode |= UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            }
        }
    }
}
