namespace BackupHub.Domain.Agents;

/// <summary>
/// What an agent reports about its machine (<c>AgentInfo</c> in PROTOCOL.md). Validated here: the values come from
/// the network and end up in the UI.
/// </summary>
public sealed record AgentDescription
{
    public const int HostnameMaxLength = 255;
    public const int VersionMaxLength = 64;

    /// <summary>Operating systems of the agents of this phase.</summary>
    public static readonly IReadOnlySet<string> KnownOs = new HashSet<string>(StringComparer.Ordinal) { "linux", "windows" };

    public static readonly IReadOnlySet<string> KnownArch = new HashSet<string>(StringComparer.Ordinal) { "x64", "arm64" };

    private AgentDescription()
    {
    }

    public string Hostname { get; private init; } = string.Empty;

    public string Os { get; private init; } = string.Empty;

    public string OsVersion { get; private init; } = string.Empty;

    public string Arch { get; private init; } = string.Empty;

    public string AgentVersion { get; private init; } = string.Empty;

    /// <summary>Empty when restic is missing.</summary>
    public string ResticVersion { get; private init; } = string.Empty;

    /// <summary>Empty when rclone is missing.</summary>
    public string RcloneVersion { get; private init; } = string.Empty;

    /// <summary>Validates the reported values; returns null with the reason when one is not acceptable.</summary>
    public static AgentDescription? TryCreate(
        string? hostname,
        string? os,
        string? osVersion,
        string? arch,
        string? agentVersion,
        string? resticVersion,
        string? rcloneVersion,
        out string? error)
    {
        error = null;
        var host = hostname?.Trim() ?? string.Empty;
        if (host.Length == 0 || host.Length > HostnameMaxLength || !IsPrintable(host))
        {
            error = "hostname";
            return null;
        }

        if (os is null || !KnownOs.Contains(os))
        {
            error = "os";
            return null;
        }

        if (arch is null || !KnownArch.Contains(arch))
        {
            error = "arch";
            return null;
        }

        string?[] versions = [osVersion, agentVersion, resticVersion, rcloneVersion];
        if (versions.Any(v => v is not null && (v.Length > VersionMaxLength || !IsPrintable(v))))
        {
            error = "version";
            return null;
        }

        if (string.IsNullOrWhiteSpace(agentVersion))
        {
            error = "agentVersion";
            return null;
        }

        return new AgentDescription
        {
            Hostname = host,
            Os = os,
            OsVersion = osVersion?.Trim() ?? string.Empty,
            Arch = arch,
            AgentVersion = agentVersion.Trim(),
            ResticVersion = resticVersion?.Trim() ?? string.Empty,
            RcloneVersion = rcloneVersion?.Trim() ?? string.Empty,
        };
    }

    private static bool IsPrintable(string value) => !value.Any(char.IsControl);
}
