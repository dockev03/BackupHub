using System.Text.RegularExpressions;
using BackupHub.Agent.Ipc;
using BackupHub.Tray.Resources;
using BackupHub.Tray.State;

namespace BackupHub.Tray.Tests;

/// <summary>The rules of CLAUDE.md that can be checked mechanically: no colour, no product name, no telemetry.</summary>
public sealed partial class GuardTests
{
    private static string Root
    {
        get
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "BackupHub.sln")))
            {
                directory = directory.Parent;
            }

            return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
        }
    }

    private static IEnumerable<string> TraySources() =>
        Directory.EnumerateFiles(Path.Combine(Root, "src", "BackupHub.Tray"), "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".axaml", StringComparison.Ordinal))
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"));

    [Fact]
    public void AColour_IsWrittenInTheTokensFileAndNowhereElse()
    {
        var offenders = TraySources().Where(f => Path.GetFileName(f) != "TrayTokens.cs").Where(f => HexColour().IsMatch(File.ReadAllText(f))).ToList();

        offenders.Should().BeEmpty("colours come from TrayTokens (docs/DESIGN-SYSTEM.md)");
    }

    [Fact]
    public void TheProductName_IsNeverWrittenInTheCodeOfTheTrayOrItsTexts()
    {
        var sources = TraySources().Append(Path.Combine(Root, "src", "BackupHub.Tray", "Resources", "Strings.resx"));
        var brand = ProductName(Path.Combine(Root, "branding", "default", "agent-brand.json"));

        // The namespace and the project keep the name (allowed); a string literal or a resource value never does.
        var offenders = sources.Where(f => Literals().Matches(File.ReadAllText(f)).Any(m => m.Value.Contains(brand, StringComparison.OrdinalIgnoreCase))).ToList();

        offenders.Should().BeEmpty();
        Strings.Keys().Select(k => Strings.Get(k)).Where(v => v.Contains(brand, StringComparison.OrdinalIgnoreCase)).Should().BeEmpty();
    }

    [Fact]
    public void TheClient_HasNoWayToQuitItselfOrToTouchTheService()
    {
        // The window, the toasts and the controller carry the same promise as the menu: no Quit, nothing on the service.
        var offenders = TraySources()
            .Where(f => Regex.IsMatch(File.ReadAllText(f), @"\.Shutdown\(|TryShutdown|Environment\.Exit|Process\.GetCurrentProcess\(\)\.Kill|ServiceController|sc\.exe|net stop|Stop-Service"))
            .ToList();

        offenders.Should().BeEmpty();
    }

    [Fact]
    public void TheClientNeverReferencesTheServer()
    {
        var project = File.ReadAllText(Path.Combine(Root, "src", "BackupHub.Tray", "BackupHub.Tray.csproj"));

        project.Should().NotContain("BackupHub.Server").And.NotContain("BackupHub.Infrastructure").And.NotContain("BackupHub.Contracts").And.NotContain("Grpc");
        project.Should().Contain("BackupHub.Agent.Ipc");
    }

    private static readonly string[] ProjectFolders = ["src", "tests", "installer"];

    [Fact]
    public void TheBuildTelemetryOfAvalonia_IsSwitchedOffInEveryAvaloniaProject()
    {
        var props = File.ReadAllText(Path.Combine(Root, "build", "AvaloniaNoTelemetry.props"));
        props.Should().Contain("<UsedAvaloniaProducts />");

        var avaloniaProjects = ProjectFolders
            .Select(folder => Path.Combine(Root, folder))
            .Where(Directory.Exists)
            .SelectMany(folder => Directory.EnumerateFiles(folder, "*.csproj", SearchOption.AllDirectories))
            .Where(project => !project.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(project => File.ReadAllText(project).Contains("\"Avalonia", StringComparison.Ordinal))
            .ToList();

        avaloniaProjects.Should().Contain(project => project.EndsWith("BackupHub.Tray.csproj", StringComparison.Ordinal));
        avaloniaProjects.Should().AllSatisfy(project => File.ReadAllText(project).Should().Contain("AvaloniaNoTelemetry.props", project));
    }

    [Fact]
    public void TheExecutableOfTheClient_IsNamedAfterTheBrand()
    {
        // The name shows in the task manager and in the Run key of the installer (09c): never the code name.
        var binaryName = Json(Path.Combine(Root, "branding", "default", "agent-brand.json"), "binaryName");

        typeof(TrayStateResolver).Assembly.GetName().Name.Should().Be(binaryName + "-tray");
    }

    [Fact]
    public void ThePipeNameOfTheClient_FollowsTheServiceNameOfTheBrand()
    {
        var name = BrandInfo.ServiceName();

        IpcProtocol.PipeName(name).Should().Be(name + ".ipc");
        name.Should().Be(ServiceNameOf(Path.Combine(Root, "branding", "default", "agent-brand.json")));
    }

    private static string ProductName(string file) => Json(file, "windowsProductName");

    private static string ServiceNameOf(string file) => Json(file, "serviceName");

    private static string Json(string file, string key) =>
        Regex.Match(File.ReadAllText(file), "\"" + key + "\"\\s*:\\s*\"([^\"]+)\"").Groups[1].Value;

    [GeneratedRegex("#[0-9A-Fa-f]{6}\\b|#[0-9A-Fa-f]{8}\\b|Color\\.FromRgb|Color\\.FromArgb|Colors\\.[A-Z]")]
    private static partial Regex HexColour();

    [GeneratedRegex("\"(?:[^\"\\\\]|\\\\.)*\"|<value>.*?</value>")]
    private static partial Regex Literals();
}
