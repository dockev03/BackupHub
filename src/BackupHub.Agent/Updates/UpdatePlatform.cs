using System.Runtime.InteropServices;
using BackupHub.Agent.Enrollment;
using BackupHub.Agent.Processes;

namespace BackupHub.Agent.Updates;

/// <summary>
/// What an update does on the operating system (10b-2): start the guard outside the service, install the checked
/// package, put the previous executable back. Fixed commands with arguments built here, never a value of the server
/// (SECURITY.md S4): only the update id, the brand's service name and paths of the agent itself.
/// </summary>
public interface IUpdatePlatform
{
    /// <summary>The runtime the packages are signed for (<c>linux-x64</c>, <c>linux-arm64</c>, <c>win-x64</c>).</summary>
    string Rid { get; }

    /// <summary>Null when updates can run here; otherwise the stable reason code (no service manager...).</summary>
    string? Unsupported();

    /// <summary>The first bytes are those of the expected package: an ELF executable (Linux), an MSI (Windows).</summary>
    bool HasExpectedFormat(ReadOnlySpan<byte> header);

    /// <summary>Starts <c>&lt;guard&gt; update-guard --config &lt;agent.json&gt;</c> so that it outlives the service.</summary>
    Task LaunchGuardAsync(UpdateRecord record, string configPath, CancellationToken cancellationToken);

    /// <summary>Installs the package and restarts the service; false when the installation failed (nothing usable installed).</summary>
    Task<bool> InstallAsync(UpdateRecord record, CancellationToken cancellationToken);

    /// <summary>Puts the guard's executable (the previous version) back in place and restarts the service.</summary>
    Task RollbackAsync(UpdateRecord record, CancellationToken cancellationToken);
}

/// <summary>Runs one fixed system command; the exit code only, the outputs stay out of the logs.</summary>
public interface ISystemCommands
{
    Task<int> RunAsync(string executable, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken);
}

/// <summary>Through <see cref="ChildProcessRunner"/>: no shell, an environment built here.</summary>
public sealed class SystemCommands : ISystemCommands
{
    public async Task<int> RunAsync(string executable, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var result = await ChildProcessRunner.RunAsync(new ChildProcessStart(executable, arguments, UpdatePlatforms.SystemEnvironment(), timeout), cancellationToken);
        return result.TimedOut ? -1 : result.ExitCode;
    }
}

public static class UpdatePlatforms
{
    /// <summary>The platform of the running agent; null on an operating system without remote updates (macOS before phase 11).</summary>
    public static IUpdatePlatform? Current(ISystemCommands commands)
    {
        var arch = AgentInfoFactory.Architecture(RuntimeInformation.OSArchitecture);
        if (OperatingSystem.IsLinux())
        {
            return new LinuxUpdatePlatform(commands, "linux-" + arch);
        }

        if (OperatingSystem.IsWindows())
        {
            return new WindowsUpdatePlatform(commands, "win-" + arch);
        }

        return null;
    }

    /// <summary>The environment of the system commands: a fixed PATH, nothing inherited from the service (S5).</summary>
    public static IReadOnlyDictionary<string, string> SystemEnvironment()
    {
        if (!OperatingSystem.IsWindows())
        {
            return new Dictionary<string, string>(StringComparer.Ordinal) { ["PATH"] = "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin" };
        }

        var root = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["SystemRoot"] = root,
            ["windir"] = root,
            ["PATH"] = Path.Combine(root, "System32"),
            ["TEMP"] = Path.Combine(root, "Temp"),
            ["TMP"] = Path.Combine(root, "Temp"),
        };
    }

    /// <summary>
    /// Copies <paramref name="source"/> next to <paramref name="target"/>, then renames it over the target: the
    /// executable is never seen half written. On Linux the copy is made executable by its owner only first.
    /// </summary>
    public static void ReplaceExecutable(string source, string target)
    {
        var staging = target + ".new";
        File.Delete(staging);
        File.Copy(source, staging);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(staging, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }

        File.Move(staging, target, overwrite: true);
    }

    /// <summary>The first executable of <paramref name="candidates"/> that exists; never searched in PATH.</summary>
    public static string? FirstExisting(params string[] candidates) => candidates.FirstOrDefault(File.Exists);
}

/// <summary>
/// systemd: the guard runs in a transient unit (<c>systemd-run</c>), outside the cgroup of the service that a restart
/// kills. The package is the agent's executable itself; the service restarts with <c>systemctl restart</c>.
/// </summary>
public sealed class LinuxUpdatePlatform(ISystemCommands commands, string rid, string? systemctl = null, string? systemdRun = null) : IUpdatePlatform
{
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromMinutes(2);
    private static readonly byte[] ElfMagic = [0x7F, (byte)'E', (byte)'L', (byte)'F'];

    private readonly string? _systemctl = systemctl ?? UpdatePlatforms.FirstExisting("/usr/bin/systemctl", "/bin/systemctl");
    private readonly string? _systemdRun = systemdRun ?? UpdatePlatforms.FirstExisting("/usr/bin/systemd-run", "/bin/systemd-run");

    public string Rid { get; } = rid;

    public string? Unsupported() => _systemctl is null || _systemdRun is null ? "no_service_manager" : null;

    public bool HasExpectedFormat(ReadOnlySpan<byte> header) => header.StartsWith(ElfMagic);

    public async Task LaunchGuardAsync(UpdateRecord record, string configPath, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        var unit = $"{record.ServiceName}-update-{record.UpdateId.ToString("N")[..12]}";
        var exit = await commands.RunAsync(
            _systemdRun ?? throw new InvalidOperationException("systemd-run is missing."),
            ["--unit", unit, "--collect", "--quiet", "--", record.GuardPath, "update-guard", "--config", configPath],
            CommandTimeout,
            cancellationToken);
        if (exit != 0)
        {
            throw new InvalidOperationException($"systemd-run exited with code {exit}.");
        }
    }

    public async Task<bool> InstallAsync(UpdateRecord record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        try
        {
            UpdatePlatforms.ReplaceExecutable(record.PackagePath, record.TargetPath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        await RestartAsync(record.ServiceName, cancellationToken);
        return true;
    }

    public async Task RollbackAsync(UpdateRecord record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        UpdatePlatforms.ReplaceExecutable(record.GuardPath, record.TargetPath);
        await RestartAsync(record.ServiceName, cancellationToken);
    }

    private async Task RestartAsync(string service, CancellationToken cancellationToken)
    {
        var systemctl = _systemctl ?? throw new InvalidOperationException("systemctl is missing.");
        // A unit left failed by the crashes of a bad version (start limit) restarts again.
        await commands.RunAsync(systemctl, ["reset-failed", service], CommandTimeout, cancellationToken);
        var exit = await commands.RunAsync(systemctl, ["restart", "--no-block", service], CommandTimeout, cancellationToken);
        if (exit != 0)
        {
            throw new InvalidOperationException($"systemctl restart exited with code {exit}.");
        }
    }
}

/// <summary>
/// Windows: the package is the brand's MSI, installed by <c>msiexec</c> (it stops and restarts the service and keeps
/// the configuration). The guard is a plain process of the service: Windows does not end it with the service.
/// </summary>
public sealed class WindowsUpdatePlatform(ISystemCommands commands, string rid, Func<UpdateRecord, string, Task>? launcher = null) : IUpdatePlatform
{
    private static readonly TimeSpan InstallTimeout = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ReleaseTimeout = TimeSpan.FromMinutes(2);
    private static readonly byte[] CompoundFileMagic = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];

    /// <summary>msiexec: success, and success that asks for a reboot (the agent does not need one).</summary>
    private static readonly int[] InstallSucceeded = [0, 3010];

    public string Rid { get; } = rid;

    public string? Unsupported() => null;

    public bool HasExpectedFormat(ReadOnlySpan<byte> header) => header.StartsWith(CompoundFileMagic);

    public Task LaunchGuardAsync(UpdateRecord record, string configPath, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (launcher is not null)
        {
            return launcher(record, configPath);
        }

        var start = new System.Diagnostics.ProcessStartInfo(record.GuardPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add("update-guard");
        start.ArgumentList.Add("--config");
        start.ArgumentList.Add(configPath);
        start.Environment.Clear();
        foreach (var (name, value) in UpdatePlatforms.SystemEnvironment())
        {
            start.Environment[name] = value;
        }

        using var process = System.Diagnostics.Process.Start(start) ?? throw new InvalidOperationException("The guard did not start.");
        return Task.CompletedTask;
    }

    public async Task<bool> InstallAsync(UpdateRecord record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        var log = Path.Combine(Path.GetDirectoryName(record.PackagePath)!, "msiexec.log");
        var exit = await commands.RunAsync(
            Path.Combine(System32(), "msiexec.exe"),
            ["/i", record.PackagePath, "/qn", "/norestart", "/l*v", log],
            InstallTimeout,
            cancellationToken);
        // Whatever the outcome, the service runs again: a failed MSI rolled itself back to the previous version.
        await commands.RunAsync(Path.Combine(System32(), "sc.exe"), ["start", record.ServiceName], CommandTimeout, cancellationToken);
        return InstallSucceeded.Contains(exit);
    }

    public async Task RollbackAsync(UpdateRecord record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        var sc = Path.Combine(System32(), "sc.exe");
        await commands.RunAsync(sc, ["stop", record.ServiceName], CommandTimeout, cancellationToken);
        // The executable stays locked until the process of the service has ended.
        var giveUp = DateTimeOffset.UtcNow + ReleaseTimeout;
        while (true)
        {
            try
            {
                UpdatePlatforms.ReplaceExecutable(record.GuardPath, record.TargetPath);
                break;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && DateTimeOffset.UtcNow < giveUp)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
            }
        }

        await commands.RunAsync(sc, ["start", record.ServiceName], CommandTimeout, cancellationToken);
    }

    private static string System32() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32");
}
