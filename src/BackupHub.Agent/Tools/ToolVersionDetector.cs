using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using BackupHub.Agent.Configuration;
using BackupHub.Agent.Enrollment;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BackupHub.Agent.Tools;

/// <summary>The external binaries the agent drives (never reimplemented).</summary>
public enum AgentTool
{
    Restic,
    Rclone,
}

/// <summary>
/// Detects the versions of restic and rclone by running <c>&lt;binary&gt; version</c>: no shell, a fixed argument,
/// a bounded output and a timeout. A missing binary or any failure gives an empty version, never an error: the
/// agent connects all the same (PHASE-02).
/// </summary>
public sealed partial class ToolVersionDetector(IOptions<AgentOptions> options, ILogger<ToolVersionDetector> logger)
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    /// <summary>Characters kept from the standard output; the rest is read and discarded.</summary>
    public const int MaxOutputLength = 4096;

    /// <summary>The configured path, or the binary next to the agent executable. PATH is never searched.</summary>
    public string PathOf(AgentTool tool)
    {
        var configured = tool == AgentTool.Restic ? options.Value.ResticPath : options.Value.RclonePath;
        if (configured is not null)
        {
            return configured;
        }

        var name = tool == AgentTool.Restic ? "restic" : "rclone";
        return Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? name + ".exe" : name);
    }

    private string? _lastResticVersion;

    /// <summary>
    /// The version of the last detection of the configured restic (at start, then at each connection), or null before
    /// the first; empty when it could not be detected.
    /// </summary>
    public string? LastResticVersion => Volatile.Read(ref _lastResticVersion);

    public async Task<string> DetectAsync(AgentTool tool, CancellationToken cancellationToken)
    {
        var version = await DetectAsync(tool, PathOf(tool), cancellationToken);
        if (tool == AgentTool.Restic)
        {
            Volatile.Write(ref _lastResticVersion, version);
        }

        return version;
    }

    /// <returns>The version (<c>0.18.0</c>), or an empty string when it cannot be detected.</returns>
    public async Task<string> DetectAsync(AgentTool tool, string executablePath, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(executablePath);
        if (!File.Exists(executablePath))
        {
            LogMissing(logger, tool, executablePath);
            return string.Empty;
        }

        var startInfo = new ProcessStartInfo(executablePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        startInfo.ArgumentList.Add("version");

        // Built from scratch like every other child (S5): "version" needs nothing from the service's environment.
        startInfo.Environment.Clear();
        foreach (var (name, value) in Updates.UpdatePlatforms.SystemEnvironment())
        {
            startInfo.Environment[name] = value;
        }

        using var process = new Process { StartInfo = startInfo };
        try
        {
            process.Start();
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or IOException)
        {
            LogFailed(logger, tool, executablePath, e.Message);
            return string.Empty;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        // Killing the process ends its output: the reads below then return, whatever the stream supports.
        await using var kill = timeout.Token.Register(() => Kill(process));
        try
        {
            process.StandardInput.Close();
            var error = DiscardAsync(process.StandardError);
            var output = await ReadBoundedAsync(process.StandardOutput);
            await error;
            await process.WaitForExitAsync(timeout.Token);
            if (process.ExitCode != 0)
            {
                LogFailed(logger, tool, executablePath, $"exit code {process.ExitCode}");
                return string.Empty;
            }

            var version = Parse(tool, output);
            if (version.Length == 0)
            {
                LogUnreadable(logger, tool, executablePath);
            }

            return version;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            LogTimeout(logger, tool, executablePath, Timeout.TotalSeconds);
            return string.Empty;
        }
        finally
        {
            Kill(process);
        }
    }

    /// <summary>The version in the first line of <c>restic version</c> or <c>rclone version</c>, or an empty string.</summary>
    public static string Parse(AgentTool tool, string output)
    {
        ArgumentNullException.ThrowIfNull(output);
        var match = (tool == AgentTool.Restic ? ResticVersion() : RcloneVersion()).Match(output);
        return match.Success ? AgentInfoFactory.Clean(match.Groups["version"].Value, AgentInfoFactory.MaxVersionLength) : string.Empty;
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader)
    {
        var kept = new StringBuilder();
        var buffer = new char[1024];
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory())) > 0)
        {
            kept.Append(buffer, 0, Math.Min(read, MaxOutputLength - kept.Length));
        }

        return kept.ToString();
    }

    private static async Task DiscardAsync(StreamReader reader)
    {
        var buffer = new char[1024];
        while (await reader.ReadAsync(buffer.AsMemory()) > 0)
        {
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // Already gone.
        }
    }

    [GeneratedRegex(@"^restic (?<version>\d+\.\d+\.\d+(?:[-+][0-9A-Za-z.-]+)?)(?:\s|$)", RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex ResticVersion();

    [GeneratedRegex(@"^rclone v(?<version>\d+\.\d+\.\d+(?:[-+][0-9A-Za-z.-]+)?)(?:\s|$)", RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex RcloneVersion();

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Tool} not found at {Path}: its version is reported empty")]
    private static partial void LogMissing(ILogger logger, AgentTool tool, string path);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Tool} at {Path} could not report its version: {Reason}")]
    private static partial void LogFailed(ILogger logger, AgentTool tool, string path, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Tool} at {Path} printed no recognizable version")]
    private static partial void LogUnreadable(ILogger logger, AgentTool tool, string path);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Tool} at {Path} did not report its version within {Seconds} s")]
    private static partial void LogTimeout(ILogger logger, AgentTool tool, string path, double seconds);
}
