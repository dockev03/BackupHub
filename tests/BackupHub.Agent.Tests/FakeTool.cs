using System.Diagnostics;
using System.Text.RegularExpressions;

namespace BackupHub.Agent.Tests;

/// <summary>Shell scripts standing for restic and rclone (Linux and macOS only: Windows does not run them).</summary>
internal static partial class FakeTool
{
    /// <summary>Writes an executable <c>#!/bin/sh</c> script. The child has no PATH: external commands need an absolute path.</summary>
    public static string Script(string directory, string name, string body)
    {
        var path = Path.Combine(directory, name);
        var content = "#!/bin/sh\n" + body.ReplaceLineEndings("\n") + "\n";
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(path, content);
            return path;
        }

        // A write descriptor opened by this process would be inherited by a child that another test forks at that
        // moment; executing the script then fails with ETXTBSY ("Text file busy"). The executable is therefore written
        // by a child process from a plain source file, then moved into place.
        var source = Path.Combine(directory, $".{name}.{Guid.NewGuid():N}.src");
        File.WriteAllText(source, content);
        try
        {
            var start = new ProcessStartInfo("/bin/sh") { UseShellExecute = false };
            foreach (var argument in new[] { "-c", "cat \"$1\" > \"$2.new\" && chmod 700 \"$2.new\" && mv -f \"$2.new\" \"$2\"", "sh", source, path })
            {
                start.ArgumentList.Add(argument);
            }

            using var writer = Process.Start(start)!;
            writer.WaitForExit();
            if (writer.ExitCode != 0)
            {
                throw new IOException($"The fake tool {path} could not be written.");
            }
        }
        finally
        {
            File.Delete(source);
        }

        return path;
    }

    /// <summary>The variable names in the output of <c>export -p</c>.</summary>
    public static string[] ExportedNames(string exportOutput) =>
        [.. ExportLine().Matches(exportOutput).Select(m => m.Groups["name"].Value)];

    [GeneratedRegex("^export (?<name>[A-Za-z_][A-Za-z0-9_]*)", RegexOptions.Multiline)]
    private static partial Regex ExportLine();
}
