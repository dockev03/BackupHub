using System.Text.RegularExpressions;
using BackupHub.Agent.Connection;
using BackupHub.Contracts;
using Microsoft.Extensions.Options;

namespace BackupHub.Agent.Configuration;

/// <summary>Refuses an <c>agent.json</c> that is incomplete or ambiguous, before the agent does anything.</summary>
public sealed partial class AgentOptionsValidator : IValidateOptions<AgentOptions>
{
    public const int MaxHookTimeoutSeconds = 24 * 3600;

    /// <summary>What the server accepts in <c>Hello</c> (PROTOCOL.md): beyond it the agent could never connect.</summary>
    public const int MaxAllowedRoots = 64;

    public const int MaxRootLength = 4096;

    public const int MaxHooks = 64;

    public ValidateOptionsResult Validate(string? name, AgentOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = new List<string>();

        if (options.ServerUrl is not { IsAbsoluteUri: true } url
            || url.Scheme != Uri.UriSchemeHttps
            || string.IsNullOrEmpty(url.Host)
            || !string.IsNullOrEmpty(url.UserInfo)
            || url.AbsolutePath != "/"
            || !string.IsNullOrEmpty(url.Query)
            || !string.IsNullOrEmpty(url.Fragment))
        {
            failures.Add("serverUrl must be an https address without path, for example https://192.168.1.10:9443.");
        }

        if (options.ConsoleUrl is not null && !ConsoleAddress.TryParse(options.ConsoleUrl.OriginalString, out _))
        {
            failures.Add("consoleUrl must be an absolute http(s) address without credentials, for example https://192.168.1.10:8443.");
        }

        try
        {
            AgentChannelTrust.ParseFingerprint(options.CaFingerprint);
        }
        catch (FormatException)
        {
            failures.Add("caFingerprint must be the SHA-256 of the CA (64 hexadecimal digits, colons allowed).");
        }

        if (!IsAbsoluteNormalized(options.DataDirectory))
        {
            failures.Add("dataDirectory must be an absolute, normalized path.");
        }

        if (!Enum.IsDefined(options.Tray.AllowRunNow))
        {
            failures.Add("tray.allowRunNow must be none, admins or everyone.");
        }

        if (options.Tray.LogPath is not null && !IsAbsoluteNormalized(options.Tray.LogPath))
        {
            failures.Add("tray.logPath must be an absolute, normalized path.");
        }

        if (options.Updates.RollbackAfterMinutes is < AgentUpdateOptions.MinRollbackAfterMinutes or > AgentUpdateOptions.MaxRollbackAfterMinutes)
        {
            failures.Add($"updates.rollbackAfterMinutes must be between {AgentUpdateOptions.MinRollbackAfterMinutes} and {AgentUpdateOptions.MaxRollbackAfterMinutes}.");
        }

        if (options.RestoreDirectory is not null && !IsAbsoluteNormalized(options.RestoreDirectory))
        {
            failures.Add("restoreDirectory must be an absolute, normalized path.");
        }
        else if (options.RestoreDirectory is not null && IsAbsoluteNormalized(options.DataDirectory)
            && IsSameOrUnder(options.DataDirectory, options.RestoreDirectory))
        {
            // Restored files never land among the agent's keys and caches (07a-2); a dedicated subfolder of dataDirectory,
            // as the install scripts create (<dataDirectory>/restore), is fine.
            failures.Add("restoreDirectory must not be dataDirectory or contain it.");
        }

        if (options.AllowedRoots.Count > MaxAllowedRoots)
        {
            failures.Add($"allowedRoots: {MaxAllowedRoots} roots at most.");
        }

        foreach (var root in options.AllowedRoots)
        {
            if (root?.Length > MaxRootLength)
            {
                failures.Add($"allowedRoots: a root is longer than {MaxRootLength} characters.");
            }
            else if (!IsAbsoluteNormalized(root))
            {
                failures.Add($"allowedRoots: '{root}' must be an absolute, normalized path.");
            }
            else if (OperatingSystem.IsWindows() && root is not null && (root.StartsWith(@"\\", StringComparison.Ordinal) || root.StartsWith("//", StringComparison.Ordinal)))
            {
                failures.Add($"allowedRoots: '{root}' must be on a local drive (no UNC or device path).");
            }
        }

        if (options.Hooks.Count > MaxHooks)
        {
            failures.Add($"hooks: {MaxHooks} hooks at most.");
        }

        foreach (var (hookName, hook) in options.Hooks)
        {
            if (!HookName().IsMatch(hookName))
            {
                failures.Add($"hooks: '{hookName}' is not a valid name (letters, digits, '.', '_' or '-', 64 characters at most).");
            }

            if (!IsAbsoluteNormalized(hook.Command))
            {
                failures.Add($"hooks.{hookName}.command must be the absolute path of an executable.");
            }

            if (hook.TimeoutSeconds is < 1 or > MaxHookTimeoutSeconds)
            {
                failures.Add($"hooks.{hookName}.timeoutSeconds must be between 1 and {MaxHookTimeoutSeconds}.");
            }
        }

        if (options.ResticPath is not null && !IsAbsoluteNormalized(options.ResticPath))
        {
            failures.Add("resticPath must be the absolute path of the restic executable.");
        }

        if (options.RclonePath is not null && !IsAbsoluteNormalized(options.RclonePath))
        {
            failures.Add("rclonePath must be the absolute path of the rclone executable.");
        }

        if (options.Docker.Path is not null && !IsAbsoluteNormalized(options.Docker.Path))
        {
            failures.Add("docker.path must be the absolute path of the docker executable.");
        }

        if (!options.Docker.Enabled && (options.Docker.AllowExec || options.Docker.AllowStopContainers))
        {
            failures.Add("docker.allowExec and docker.allowStopContainers require docker.enabled.");
        }

        foreach (var (tool, path) in options.Databases.Tools)
        {
            if (BackupHub.Agent.Databases.DatabaseTools.Parse(tool) is null)
            {
                failures.Add($"databases.tools: '{tool}' is not a known client ({string.Join(", ", BackupHub.Agent.Databases.DatabaseTools.Names)}).");
            }
            else if (!IsAbsoluteNormalized(path))
            {
                failures.Add($"databases.tools.{tool} must be the absolute path of the executable.");
            }
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    /// <summary>Absolute and already in canonical form: no relative segment can widen a root.</summary>
    private static bool IsAbsoluteNormalized(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0', StringComparison.Ordinal) || !Path.IsPathFullyQualified(path))
        {
            return false;
        }

        var trimmed = Path.TrimEndingDirectorySeparator(path);
        return string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)), trimmed, StringComparison.Ordinal);
    }

    private static bool IsSameOrUnder(string path, string folder)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var a = Path.TrimEndingDirectorySeparator(path);
        var b = Path.TrimEndingDirectorySeparator(folder);
        return string.Equals(a, b, comparison)
            || a.StartsWith(b.EndsWith(Path.DirectorySeparatorChar) ? b : b + Path.DirectorySeparatorChar, comparison);
    }

    /// <summary>Letters, digits, '.', '_' or '-', 64 characters at most, as the server checks it too.</summary>
    public static bool IsValidHookName(string? name) => name is not null && HookName().IsMatch(name);

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex HookName();
}
