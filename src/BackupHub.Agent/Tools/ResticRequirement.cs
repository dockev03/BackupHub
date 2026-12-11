using System.Globalization;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BackupHub.Agent.Tools;

/// <summary>
/// The restic version the agent needs: 0.17 brought <c>backup --stdin-from-command</c> (database dumps, DATABASES.md)
/// and exit code 10 for a missing repository. Checked at start (an error in the log) and before each run, against the
/// last detected version: a run is refused when restic is known to be older. An undetected version is not refused:
/// a missing binary already fails the run, and an unreadable version is no proof of an old one.
/// </summary>
public static class ResticRequirement
{
    public static readonly Version MinimumVersion = new(0, 17, 0);

    /// <summary>The message of a refused run, or null when <paramref name="detected"/> is recent enough or unknown.</summary>
    public static string? Refusal(string? detected) =>
        TryParse(detected, out var version) && version < MinimumVersion
            ? $"restic {detected} is too old: version {MinimumVersion.ToString(3)} or later is required."
            : null;

    /// <summary>Major, minor and patch of <c>0.18.1</c> or <c>0.17.0-dev</c>; false for an empty or unreadable version.</summary>
    public static bool TryParse(string? detected, out Version version)
    {
        version = new Version(0, 0);
        if (string.IsNullOrEmpty(detected))
        {
            return false;
        }

        var end = detected.IndexOfAny(['-', '+']);
        var parts = (end < 0 ? detected : detected[..end]).Split('.');
        if (parts.Length != 3
            || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major)
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minor)
            || !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var patch))
        {
            return false;
        }

        version = new Version(major, minor, patch);
        return true;
    }
}

/// <summary>Detects restic once at the agent's start and logs an error when it is too old (<see cref="ResticRequirement"/>).</summary>
public sealed partial class ResticVersionCheck(ToolVersionDetector tools, ILogger<ResticVersionCheck> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var version = await tools.DetectAsync(AgentTool.Restic, cancellationToken);
        if (ResticRequirement.Refusal(version) is not null)
        {
            LogTooOld(logger, version, ResticRequirement.MinimumVersion.ToString(3));
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(Level = LogLevel.Error, Message = "restic {Version} is too old: version {Minimum} or later is required, every run will be refused.")]
    private static partial void LogTooOld(ILogger logger, string version, string minimum);
}
