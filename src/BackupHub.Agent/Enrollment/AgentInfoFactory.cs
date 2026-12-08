using System.Reflection;
using System.Runtime.InteropServices;
using BackupHub.Contracts.V1;

namespace BackupHub.Agent.Enrollment;

/// <summary>What the agent tells the server about its machine (PROTOCOL.md, <c>AgentInfo</c>).</summary>
public static class AgentInfoFactory
{
    public const int MaxHostnameLength = 255;
    public const int MaxVersionLength = 64;

    public static AgentInfo Create() => new()
    {
        Hostname = Clean(Environment.MachineName, MaxHostnameLength),
        Os = OperatingSystemName(),
        OsVersion = Clean(RuntimeInformation.OSDescription, MaxVersionLength),
        Arch = Architecture(RuntimeInformation.OSArchitecture),
        AgentVersion = Clean(AgentVersion(), MaxVersionLength),
        // Filled in by the Hello of each connection (AgentHelloFactory); empty means "not detected".
        ResticVersion = string.Empty,
        RcloneVersion = string.Empty,
    };

    public static string OperatingSystemName() =>
        OperatingSystem.IsWindows() ? "windows"
        : OperatingSystem.IsLinux() ? "linux"
        : OperatingSystem.IsMacOS() ? "macos"
        : "unknown";

    public static string Architecture(Architecture architecture) => architecture switch
    {
        System.Runtime.InteropServices.Architecture.X64 => "x64",
        System.Runtime.InteropServices.Architecture.Arm64 => "arm64",
        _ => architecture.ToString().ToLowerInvariant(),
    };

    /// <summary>The informational version without its source revision (<c>1.2.3+abcdef</c> gives <c>1.2.3</c>).</summary>
    public static string AgentVersion()
    {
        var version = typeof(AgentInfoFactory).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return string.IsNullOrWhiteSpace(version) ? "0.0.0" : version.Split('+')[0];
    }

    /// <summary>Printable characters only, trimmed to what the server accepts.</summary>
    public static string Clean(string value, int maxLength)
    {
        ArgumentNullException.ThrowIfNull(value);
        var printable = new string(value.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return printable.Length <= maxLength ? printable : printable[..maxLength].TrimEnd();
    }
}
