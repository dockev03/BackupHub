using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;

namespace BackupHub.Agent.Tests.Distribution;

/// <summary>Result of an external process run by a distribution test.</summary>
internal sealed record ProcessResult(int ExitCode, string Output, string Error)
{
    public string All => Output + Error;
}

/// <summary>Helpers shared by the packaging tests (W04, W05): MSBuild renderings and the installer sandbox.</summary>
internal static class DistributionTools
{
    public const string AcmeBrand = """
        {
          "serviceName": "acme-backup-agent",
          "displayName": "Acme Backup Agent",
          "binaryName": "acme-backup",
          "linuxInstallDir": "/opt/acme-backup",
          "linuxConfigDir": "/etc/acme-backup",
          "linuxDataDir": "/var/lib/acme-backup",
          "windowsCompany": "Acme",
          "windowsProductName": "Acme Backup Agent"
        }
        """;

    public static string RepoRoot { get; } = FindRepoRoot();

    public static string DistributionProject => Path.Combine(RepoRoot, "deploy", "agent", "Agent.Distribution.proj");

    public static string PinnedTools => Path.Combine(RepoRoot, "deploy", "agent", "tools.json");

    public static string NewTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "backuphub-dist-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    public static string WriteFile(string directory, string name, string content)
    {
        var path = Path.Combine(directory, name);
        File.WriteAllText(path, content);
        return path;
    }

    public static string Dotnet => Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host ? host : "dotnet";

    public static ProcessResult Run(string fileName, IEnumerable<string> arguments, string? stdin = null, IDictionary<string, string?>? environment = null)
    {
        var start = new ProcessStartInfo(fileName)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment.Remove("AGENT_ENROLL_TOKEN");
        foreach (var (name, value) in environment ?? new Dictionary<string, string?>())
        {
            if (value is null)
            {
                start.Environment.Remove(name);
            }
            else
            {
                start.Environment[name] = value;
            }
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException("The process did not start.");
        var output = Task.Run(process.StandardOutput.ReadToEnd);
        var error = Task.Run(process.StandardError.ReadToEnd);
        if (stdin is not null)
        {
            process.StandardInput.Write(stdin);
        }

        process.StandardInput.Close();
        if (!process.WaitForExit(TimeSpan.FromMinutes(3)))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"{fileName} did not finish in time.");
        }

        return new ProcessResult(process.ExitCode, output.Result, error.Result);
    }

    /// <summary>Runs the rendering target of <c>Agent.Distribution.proj</c>.</summary>
    public static ProcessResult Render(string rid, string brandFile, string stageDirectory, string? toolsFile = null) =>
        Run(Dotnet,
        [
            "msbuild", DistributionProject, "-nologo", "-target:Render",
            $"-p:Rid={rid}", $"-p:AgentBrandFile={brandFile}", $"-p:StageDir={stageDirectory}",
            $"-p:ToolsFile={toolsFile ?? PinnedTools}",
        ]);

    /// <summary>Evaluates properties of the agent project for a brand, without building it.</summary>
    public static JsonElement EvaluateAgentProject(string brandFile, params string[] properties)
    {
        var arguments = new List<string>
        {
            "msbuild", Path.Combine(RepoRoot, "src", "BackupHub.Agent", "BackupHub.Agent.csproj"), "-nologo",
            $"-p:AgentBrandFile={brandFile}",
        };
        arguments.AddRange(properties.Select(p => "-getProperty:" + p));
        var result = Run(Dotnet, arguments);
        result.ExitCode.Should().Be(0, result.All);
        return JsonDocument.Parse(result.Output).RootElement.GetProperty("Properties").Clone();
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "BackupHub.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("BackupHub.sln not found above the test binaries.");
    }
}

/// <summary>
/// A rendered Linux package with a stub agent and fake restic and rclone archives, installed under a temporary
/// <c>--root</c>. The pinned SHA-256 of the fake archives is baked in the script like the real ones are.
/// </summary>
[UnsupportedOSPlatform("windows")]
internal sealed class InstallerSandbox : IDisposable
{
    public const string Token = "tok-AbC123_secret-value-0123456789";
    public const string Fingerprint = "AB:CD:EF:01:23:45:67:89:AB:CD:EF:01:23:45:67:89:AB:CD:EF:01:23:45:67:89:AB:CD:EF:01:23:45:67:89";

    private readonly string _work = DistributionTools.NewTempDirectory();

    private InstallerSandbox()
    {
    }

    public string Root => Path.Combine(_work, "root");

    public string Package => Path.Combine(_work, "package");

    public string ToolsDirectory => Path.Combine(_work, "tools");

    public string StubLog => Path.Combine(_work, "stub.log");

    public string ConfigFile => Path.Combine(Root, "etc", "acme-backup", "agent.json");

    public string InstallDirectory => Path.Combine(Root, "opt", "acme-backup");

    public string DataDirectory => Path.Combine(Root, "var", "lib", "acme-backup");

    public string UnitFile => Path.Combine(Root, "etc", "systemd", "system", "acme-backup-agent.service");

    public string ResticArchive => Path.Combine(ToolsDirectory, "restic_9.9.9_linux_amd64.bz2");

    public static InstallerSandbox Create()
    {
        var sandbox = new InstallerSandbox();
        Directory.CreateDirectory(sandbox.Root);
        CopyDirectory(Template.Value.Package, sandbox.Package);
        CopyDirectory(Template.Value.Tools, sandbox.ToolsDirectory);
        return sandbox;
    }

    public ProcessResult Install(IEnumerable<string> extraArguments, string? stdin = null, IDictionary<string, string?>? environment = null)
    {
        var arguments = new List<string> { Path.Combine(Package, "install.sh"), "--root", Root, "--tools-dir", ToolsDirectory, "--no-service" };
        arguments.AddRange(extraArguments);
        var variables = new Dictionary<string, string?>
        {
            ["STUB_LOG"] = StubLog,
            ["STUB_IDENTITY_DIR"] = Path.Combine(DataDirectory, "identity"),
        };
        foreach (var (name, value) in environment ?? new Dictionary<string, string?>())
        {
            variables[name] = value;
        }

        return DistributionTools.Run("bash", arguments, stdin, variables);
    }

    public static IEnumerable<string> FirstInstallArguments(params string[] more) =>
        new[] { "--server", "https://192.168.1.10:9443", "--ca-fingerprint", Fingerprint, "--allowed-root", "/srv", "--allowed-root", "/etc" }.Concat(more);

    public string Log() => File.Exists(StubLog) ? File.ReadAllText(StubLog) : string.Empty;

    public bool NothingWasInstalled() =>
        !Directory.Exists(Path.Combine(Root, "opt")) && !Directory.Exists(Path.Combine(Root, "etc")) && !Directory.Exists(Path.Combine(Root, "var"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_work, recursive: true);
        }
        catch (IOException)
        {
            // A temporary folder left behind is harmless.
        }
    }

    // Rendering the package costs an MSBuild run: done once, then copied for every test.
    private static readonly Lazy<(string Package, string Tools)> Template = new(BuildTemplate);

    private static (string Package, string Tools) BuildTemplate()
    {
        var shared = DistributionTools.NewTempDirectory();
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try
            {
                Directory.Delete(shared, recursive: true);
            }
            catch (IOException)
            {
                // A temporary folder left behind is harmless.
            }
        };
        var toolsDirectory = Path.Combine(shared, "tools");
        var package = Path.Combine(shared, "package");
        Directory.CreateDirectory(toolsDirectory);

        var resticScript = Path.Combine(shared, "restic");
        File.WriteAllText(resticScript, "#!/bin/sh\necho restic 9.9.9\n");
        DistributionTools.Run("bzip2", ["-k", "-f", resticScript]).ExitCode.Should().Be(0);
        var resticArchive = Path.Combine(toolsDirectory, "restic_9.9.9_linux_amd64.bz2");
        File.Move(resticScript + ".bz2", resticArchive);

        var rcloneArchive = Path.Combine(toolsDirectory, "rclone-v9.9.9-linux-amd64.zip");
        using (var zip = ZipFile.Open(rcloneArchive, ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("rclone-v9.9.9-linux-amd64/rclone");
            using var writer = new StreamWriter(entry.Open());
            writer.Write("#!/bin/sh\necho rclone v9.9.9\n");
        }

        var tools = DistributionTools.WriteFile(shared, "tools.json", ToolsJson(resticArchive, rcloneArchive));
        var brand = DistributionTools.WriteFile(shared, "agent-brand.json", DistributionTools.AcmeBrand);
        var render = DistributionTools.Render("linux-x64", brand, package, tools);
        render.ExitCode.Should().Be(0, render.All);

        // The agent binary is a stub that records how it was called, enrolls by creating the identity certificate.
        var stub = Path.Combine(package, "acme-backup");
        File.WriteAllText(stub, """
            #!/bin/sh
            { printf 'argv:'; for a in "$@"; do printf ' [%s]' "$a"; done; printf '\n'; printf 'envtoken:%s\n' "${AGENT_ENROLL_TOKEN-unset}"; } >> "$STUB_LOG"
            if [ "$1" = enroll ]; then
              IFS= read -r token || true
              printf 'stdin:%s\n' "$token" >> "$STUB_LOG"
              mkdir -p "$STUB_IDENTITY_DIR" && : > "$STUB_IDENTITY_DIR/agent.crt"
            fi
            """.Replace("\r\n", "\n", StringComparison.Ordinal));
        File.SetUnixFileMode(stub, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return (package, toolsDirectory);
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.GetFiles(source))
        {
            var target = Path.Combine(destination, Path.GetFileName(file));
            File.Copy(file, target);
            File.SetUnixFileMode(target, File.GetUnixFileMode(file));
        }
    }

    private static string ToolsJson(string resticArchive, string rcloneArchive) => JsonSerializer.Serialize(new
    {
        restic = Tool("9.9.9", resticArchive, "bz2", string.Empty, "linux-x64"),
        rclone = Tool("9.9.9", rcloneArchive, "zip", "rclone-v9.9.9-linux-amd64/rclone", "linux-x64"),
    });

    private static object Tool(string version, string archive, string format, string entry, string rid) => new
    {
        version,
        assets = new Dictionary<string, object>
        {
            [rid] = new
            {
                url = "https://example.invalid/releases/" + Path.GetFileName(archive),
                sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(archive))).ToLower(CultureInfo.InvariantCulture),
                format,
                entry,
            },
        },
    };

    internal static string Mode(string path) => Convert.ToString((int)File.GetUnixFileMode(path), 8).TrimStart('0');
}
