using System.Text.RegularExpressions;

namespace BackupHub.Agent.Tests;

/// <summary>Shell scripts standing for restic and rclone (Linux and macOS only: Windows does not run them).</summary>
internal static partial class FakeTool
{
    /// <summary>Writes an executable <c>#!/bin/sh</c> script. The child has no PATH: external commands need an absolute path.</summary>
    public static string Script(string directory, string name, string body)
    {
        var path = Path.Combine(directory, name);
        File.WriteAllText(path, "#!/bin/sh\n" + body.ReplaceLineEndings("\n") + "\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return path;
    }

    /// <summary>The variable names in the output of <c>export -p</c>.</summary>
    public static string[] ExportedNames(string exportOutput) =>
        [.. ExportLine().Matches(exportOutput).Select(m => m.Groups["name"].Value)];

    [GeneratedRegex("^export (?<name>[A-Za-z_][A-Za-z0-9_]*)", RegexOptions.Multiline)]
    private static partial Regex ExportLine();
}
