using BackupHub.Agent.Configuration;
using BackupHub.Agent.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace BackupHub.Agent.Tests;

/// <summary>Phase 02, sub-step 02a-2: agent.json is loaded and validated before the agent does anything.</summary>
public sealed class AgentOptionsTests
{
    private static readonly string Root = OperatingSystem.IsWindows() ? @"C:\" : "/";

    private static string Abs(params string[] parts) => Path.Combine([Root, .. parts]);

    private static readonly string Fingerprint = new('A', 64);

    private static AgentOptions Valid()
    {
        var options = new AgentOptions
        {
            ServerUrl = new Uri("https://192.168.1.10:9443"),
            CaFingerprint = Fingerprint,
            DataDirectory = Abs("var", "lib", "agent"),
        };
        options.AllowedRoots.Add(Abs("srv"));
        options.Hooks["pre-maintenance"] = new AgentHookOptions { Command = Abs("usr", "local", "sbin", "pre.sh"), TimeoutSeconds = 600 };
        return options;
    }

    private static ValidateOptionsResult Validate(AgentOptions options) => new AgentOptionsValidator().Validate(null, options);

    [Fact]
    public void ValidOptions_AreAccepted()
    {
        Validate(Valid()).Succeeded.Should().BeTrue();
    }

    [Fact]
    public void Fingerprint_WithColons_IsAccepted()
    {
        var options = Valid();
        options.CaFingerprint = string.Join(':', Enumerable.Repeat("AB", 32));

        Validate(options).Succeeded.Should().BeTrue();
    }

    [Fact]
    public void ARestoreDirectory_InADedicatedSubfolderOfDataDirectory_IsAccepted()
    {
        // As the install scripts lay it out: <dataDirectory>/restore.
        var options = Valid();
        options.RestoreDirectory = Path.Combine(options.DataDirectory, "restore");

        Validate(options).Succeeded.Should().BeTrue();
    }

    [Fact]
    public void TheTrayDefaults_AllowOnlyAdministratorsToStartABackup()
    {
        var options = Valid();

        options.Tray.AllowRunNow.Should().Be(TrayRunPolicy.Admins);
        options.Tray.LogPath.Should().BeNull();
        Validate(options).Succeeded.Should().BeTrue();
    }

    [Fact]
    public void TheUpdateDefaults_AllowSignedUpdates_WithARollbackAfterTenMinutes()
    {
        var options = Valid();

        options.Updates.AllowRemoteUpdate.Should().BeTrue();
        options.Updates.AllowDowngrade.Should().BeFalse();
        options.Updates.RollbackAfterMinutes.Should().Be(10);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(60, true)]
    [InlineData(61, false)]
    public void RollbackAfterMinutes_IsBounded(int minutes, bool valid)
    {
        var options = Valid();
        options.Updates.RollbackAfterMinutes = minutes;

        Validate(options).Succeeded.Should().Be(valid);
    }

    [Theory]
    [InlineData("none", TrayRunPolicy.None)]
    [InlineData("admins", TrayRunPolicy.Admins)]
    [InlineData("everyone", TrayRunPolicy.Everyone)]
    [InlineData("Everyone", TrayRunPolicy.Everyone)]
    public void TrayAllowRunNow_IsReadFromAgentJson(string value, TrayRunPolicy expected)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["serverUrl"] = "https://192.168.1.10:9443",
            ["caFingerprint"] = Fingerprint,
            ["dataDirectory"] = Abs("var", "lib", "agent"),
            ["tray:allowRunNow"] = value,
        }).Build();
        var services = new ServiceCollection().AddLogging();
        AgentHost.AddAgentServices(services, configuration);
        using var provider = services.BuildServiceProvider();

        var tray = provider.GetRequiredService<IOptionsMonitor<AgentOptions>>().CurrentValue.Tray;

        tray.AllowRunNow.Should().Be(expected);
    }

    [Fact]
    public void ATrayPolicyOutsideTheThreeValues_IsRefused()
    {
        var options = Valid();
        options.Tray.AllowRunNow = (TrayRunPolicy)42;

        Validate(options).Failures.Should().ContainSingle().Which.Should().Contain("tray.allowRunNow");
    }

    [Fact]
    public void ARelativeTrayLogPath_IsRefused()
    {
        var options = Valid();
        options.Tray.LogPath = "logs";

        Validate(options).Failures.Should().ContainSingle().Which.Should().Contain("tray.logPath");

        options.Tray.LogPath = Abs("var", "log", "agent");
        Validate(options).Succeeded.Should().BeTrue();
    }

    [Theory]
    [InlineData("https://backup.example:8443")]
    [InlineData("http://192.168.1.10:8080/console/")]
    public void AConsoleUrl_InHttpOrHttps_IsAccepted(string url)
    {
        var options = Valid();
        options.ConsoleUrl = new Uri(url);

        Validate(options).Succeeded.Should().BeTrue();
    }

    [Theory]
    [InlineData("ftp://backup.example")]
    [InlineData("file:///C:/console.html")]
    [InlineData("https://user:pw@backup.example:8443")]
    public void AConsoleUrl_TheTrayMayNotOpen_IsRefused(string url)
    {
        var options = Valid();
        options.ConsoleUrl = new Uri(url);

        Validate(options).Failures.Should().ContainSingle().Which.Should().Contain("consoleUrl");
    }

    public static TheoryData<string> InvalidCases => new()
    {
        "http-url", "url-with-path", "url-with-credentials", "no-url", "short-fingerprint", "relative-data", "relative-root",
        "dotted-root", "relative-hook", "hook-timeout", "hook-name", "docker-exec-without-docker", "relative-restore", "data-in-restore", "restore-is-data",
        "relative-restic", "relative-rclone", "relative-docker", "too-many-roots", "too-long-root", "too-many-hooks",
    };

    [Theory]
    [MemberData(nameof(InvalidCases))]
    public void InvalidOptions_AreRejected(string invalidCase)
    {
        var options = Valid();
        switch (invalidCase)
        {
            case "http-url": options.ServerUrl = new Uri("http://192.168.1.10:9443"); break;
            case "url-with-path": options.ServerUrl = new Uri("https://192.168.1.10:9443/agents"); break;
            case "url-with-credentials": options.ServerUrl = new Uri("https://user:pw@192.168.1.10:9443"); break;
            case "no-url": options.ServerUrl = null; break;
            case "short-fingerprint": options.CaFingerprint = "ABCD"; break;
            case "relative-data": options.DataDirectory = "data"; break;
            case "relative-root": options.AllowedRoots.Add("srv"); break;
            case "dotted-root": options.AllowedRoots.Add(Abs("srv", "..", "etc")); break;
            case "relative-hook": options.Hooks["x"] = new AgentHookOptions { Command = "pre.sh" }; break;
            case "hook-timeout": options.Hooks["pre-maintenance"].TimeoutSeconds = 0; break;
            case "hook-name": options.Hooks["bad name"] = new AgentHookOptions { Command = Abs("bin", "true") }; break;
            case "docker-exec-without-docker": options.Docker.AllowExec = true; break;
            case "relative-restore": options.RestoreDirectory = "restore"; break;
            case "data-in-restore": options.RestoreDirectory = Path.GetDirectoryName(options.DataDirectory); break;
            case "restore-is-data": options.RestoreDirectory = options.DataDirectory; break;
            case "relative-restic": options.ResticPath = "restic"; break;
            case "relative-rclone": options.RclonePath = Abs("opt", "..", "rclone"); break;
            case "relative-docker": options.Docker.Path = "docker"; break;
            case "too-many-roots":
                for (var i = 0; i < AgentOptionsValidator.MaxAllowedRoots; i++)
                {
                    options.AllowedRoots.Add(Abs("srv" + i));
                }

                break;
            case "too-long-root": options.AllowedRoots.Add(Abs(new string('a', AgentOptionsValidator.MaxRootLength))); break;
            case "too-many-hooks":
                for (var i = 0; i < AgentOptionsValidator.MaxHooks; i++)
                {
                    options.Hooks["hook" + i] = new AgentHookOptions { Command = Abs("bin", "true") };
                }

                break;
            default: throw new ArgumentOutOfRangeException(nameof(invalidCase));
        }

        Validate(options).Failed.Should().BeTrue();
    }

    [Theory]
    [InlineData(@"\\server\share")]
    [InlineData(@"\\?\C:\data")]
    [InlineData(@"\\.\C:\data")]
    public void WindowsNetworkOrDeviceRoots_AreRefused(string root)
    {
        // Phase 03, sub-step 03a: only local drives are browsable.
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows paths.");
        var options = Valid();
        options.AllowedRoots.Add(root);

        Validate(options).Failed.Should().BeTrue();
    }

    [Fact]
    public void AbsoluteToolPaths_AreAccepted()
    {
        var options = Valid();
        options.ResticPath = Abs("opt", "agent", "restic");
        options.RclonePath = Abs("usr", "bin", "rclone");

        Validate(options).Succeeded.Should().BeTrue();
    }

    [Fact]
    public void AgentJson_IsBoundAsDocumented()
    {
        var json = $$"""
            {
              "serverUrl": "https://192.168.1.10:9443",
              "caFingerprint": "{{Fingerprint}}",
              "dataDirectory": {{Quote(Abs("var", "lib", "agent"))}},
              "allowedRoots": [ {{Quote(Abs("srv"))}}, {{Quote(Abs("etc"))}} ],
              "hooks": { "pre-maintenance": { "command": {{Quote(Abs("usr", "local", "sbin", "pre.sh"))}}, "timeoutSeconds": 120 } },
              "docker": { "enabled": true, "allowExec": true },
              "tray": { "allowRunNow": "admins" }
            }
            """;
        var path = Path.Combine(Directory.CreateTempSubdirectory("bh-agent-").FullName, "agent.json");
        File.WriteAllText(path, json);
        var configuration = new ConfigurationBuilder().AddJsonFile(path).Build();
        var services = new ServiceCollection().AddLogging();
        AgentHost.AddAgentServices(services, configuration);
        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<AgentOptions>>().Value;

        options.ServerUrl.Should().Be(new Uri("https://192.168.1.10:9443"));
        options.AllowedRoots.Should().Equal(Abs("srv"), Abs("etc"));
        options.Hooks.Should().ContainKey("pre-maintenance").WhoseValue.TimeoutSeconds.Should().Be(120);
        options.Docker.Enabled.Should().BeTrue();
        options.Docker.AllowExec.Should().BeTrue();
        options.Docker.AllowStopContainers.Should().BeFalse();
    }

    [Fact]
    public void InvalidAgentJson_FailsOnFirstUse()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["serverUrl"] = "http://x" }).Build();
        var services = new ServiceCollection().AddLogging();
        AgentHost.AddAgentServices(services, configuration);
        using var provider = services.BuildServiceProvider();

        var read = () => provider.GetRequiredService<IOptions<AgentOptions>>().Value;

        read.Should().Throw<OptionsValidationException>().Which.Failures.Should().Contain(f => f.Contains("serverUrl", StringComparison.Ordinal));
    }

    private static string Quote(string value) => System.Text.Json.JsonSerializer.Serialize(value);
}
