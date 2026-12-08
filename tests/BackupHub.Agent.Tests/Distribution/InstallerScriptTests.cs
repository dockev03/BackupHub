using System.Text.Json;

namespace BackupHub.Agent.Tests.Distribution;

/// <summary>
/// W05 install.sh against fake restic and rclone archives, in a temporary <c>--root</c>. The real archives, the
/// real systemd unit and the Windows script are exercised by the CI jobs of the agent packages.
/// </summary>
[Collection("Distribution")]
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class InstallerScriptTests : IDisposable
{
    private readonly InstallerSandbox _sandbox;

    public InstallerScriptTests()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "install.sh runs on Linux.");
        _sandbox = InstallerSandbox.Create();
    }

    [Fact]
    public void FirstInstallation_InstallsTheProgramFilesWithTheExpectedModes_AndWritesAgentJson()
    {
        var result = _sandbox.Install(InstallerSandbox.FirstInstallArguments("--token-stdin"), InstallerSandbox.Token + "\n");

        result.ExitCode.Should().Be(0, result.All);
        InstallerSandbox.Mode(Path.Combine(_sandbox.InstallDirectory, "acme-backup")).Should().Be("755");
        InstallerSandbox.Mode(Path.Combine(_sandbox.InstallDirectory, "restic")).Should().Be("755");
        InstallerSandbox.Mode(Path.Combine(_sandbox.InstallDirectory, "rclone")).Should().Be("755");
        InstallerSandbox.Mode(_sandbox.ConfigFile).Should().Be("600");
        InstallerSandbox.Mode(_sandbox.DataDirectory).Should().Be("700");
        InstallerSandbox.Mode(Path.Combine(_sandbox.DataDirectory, "restore")).Should().Be("700");
        File.ReadAllText(Path.Combine(_sandbox.InstallDirectory, "restic")).Should().Contain("restic 9.9.9");
        File.ReadAllText(Path.Combine(_sandbox.InstallDirectory, "rclone")).Should().Contain("rclone v9.9.9");

        using var config = JsonDocument.Parse(File.ReadAllText(_sandbox.ConfigFile));
        var root = config.RootElement;
        root.GetProperty("serverUrl").GetString().Should().Be("https://192.168.1.10:9443");
        root.GetProperty("caFingerprint").GetString().Should().Be(InstallerSandbox.Fingerprint.Replace(":", string.Empty, StringComparison.Ordinal).ToLowerInvariant());
        root.GetProperty("dataDirectory").GetString().Should().Be("/var/lib/acme-backup");
        root.GetProperty("allowedRoots").EnumerateArray().Select(e => e.GetString()).Should().Equal("/srv", "/etc");
        root.GetProperty("resticPath").GetString().Should().Be("/opt/acme-backup/restic");
        root.GetProperty("rclonePath").GetString().Should().Be("/opt/acme-backup/rclone");

        var unit = File.ReadAllText(_sandbox.UnitFile);
        unit.Should().Contain("RestartPreventExitStatus=4").And.Contain("ExecStart=/opt/acme-backup/acme-backup run");
    }

    [Fact]
    public void TheToken_ReachesTheAgentOnItsStandardInputOnly()
    {
        var result = _sandbox.Install(InstallerSandbox.FirstInstallArguments("--token-stdin"), InstallerSandbox.Token + "\n");

        result.ExitCode.Should().Be(0, result.All);
        var log = _sandbox.Log();
        log.Should().Contain("argv: [enroll] [--config]").And.Contain("[--token-stdin]");
        log.Should().Contain("stdin:" + InstallerSandbox.Token);
        log.Should().Contain("envtoken:unset");
        log.Split("stdin:")[0].Should().NotContain(InstallerSandbox.Token, "the arguments are readable by other users");
        result.All.Should().NotContain(InstallerSandbox.Token);
        File.ReadAllText(_sandbox.ConfigFile).Should().NotContain(InstallerSandbox.Token);
    }

    [Fact]
    public void TheToken_CanComeFromTheEnvironment_AndIsNotPassedOnToTheAgentEnvironment()
    {
        var result = _sandbox.Install(InstallerSandbox.FirstInstallArguments(), environment: new Dictionary<string, string?> { ["AGENT_ENROLL_TOKEN"] = InstallerSandbox.Token });

        result.ExitCode.Should().Be(0, result.All);
        _sandbox.Log().Should().Contain("stdin:" + InstallerSandbox.Token).And.Contain("envtoken:unset");
        result.All.Should().NotContain(InstallerSandbox.Token);
    }

    [Theory]
    [InlineData("--token")]
    [InlineData("--token=" + InstallerSandbox.Token)]
    public void TheToken_AsAnArgument_IsRefused_AndNothingIsInstalled(string option)
    {
        var arguments = option == "--token" ? InstallerSandbox.FirstInstallArguments("--token", InstallerSandbox.Token) : InstallerSandbox.FirstInstallArguments(option);

        var result = _sandbox.Install(arguments);

        result.ExitCode.Should().Be(2);
        result.Error.Should().Contain("AGENT_ENROLL_TOKEN").And.NotContain(InstallerSandbox.Token);
        _sandbox.NothingWasInstalled().Should().BeTrue();
    }

    [Fact]
    public void WithoutAToken_TheInstallationIsRefused_UnlessEnrollmentIsSkipped()
    {
        var refused = _sandbox.Install(InstallerSandbox.FirstInstallArguments());

        refused.ExitCode.Should().Be(2);
        _sandbox.NothingWasInstalled().Should().BeTrue();

        var skipped = _sandbox.Install(InstallerSandbox.FirstInstallArguments("--no-enroll"));

        skipped.ExitCode.Should().Be(0, skipped.All);
        _sandbox.Log().Should().BeEmpty("the agent was not asked to enroll");
        File.Exists(_sandbox.ConfigFile).Should().BeTrue();
    }

    [Fact]
    public void AChecksumMismatch_StopsTheInstallation_BeforeAnythingIsInstalled()
    {
        File.AppendAllText(_sandbox.ResticArchive, "tampered");

        var result = _sandbox.Install(InstallerSandbox.FirstInstallArguments("--no-enroll"));

        result.ExitCode.Should().NotBe(0);
        result.Error.Should().Contain("SHA-256 mismatch").And.Contain("restic_9.9.9_linux_amd64.bz2");
        _sandbox.NothingWasInstalled().Should().BeTrue();
    }

    [Theory]
    [InlineData("--server", "http://192.168.1.10:9443")]
    [InlineData("--server", "https://192.168.1.10:9443/path")]
    [InlineData("--server", "https://host;rm -rf /")]
    [InlineData("--ca-fingerprint", "abcdef")]
    [InlineData("--ca-fingerprint", "zz:cd:ef:01:23:45:67:89:ab:cd:ef:01:23:45:67:89:ab:cd:ef:01:23:45:67:89:ab:cd:ef:01:23:45:67:89")]
    [InlineData("--allowed-root", "relative/path")]
    [InlineData("--allowed-root", "/srv/a\"b")]
    [InlineData("--allowed-root", "/srv/a\\b")]
    [InlineData("--allowed-root", "/srv/../etc")]
    [InlineData("--allowed-root", "/srv/")]
    public void InvalidInputs_AreRefused_BeforeAnyChange(string option, string value)
    {
        var arguments = new Dictionary<string, string>
        {
            ["--server"] = "https://192.168.1.10:9443",
            ["--ca-fingerprint"] = InstallerSandbox.Fingerprint,
            ["--allowed-root"] = "/srv",
        };
        arguments[option] = value;

        var result = _sandbox.Install(arguments.SelectMany(a => new[] { a.Key, a.Value }).Append("--no-enroll"));

        result.ExitCode.Should().Be(2, result.All);
        result.Error.Should().Contain(option);
        _sandbox.NothingWasInstalled().Should().BeTrue();
    }

    [Fact]
    public void ARerun_KeepsTheConfiguration_AndDoesNotEnrollAgain()
    {
        _sandbox.Install(InstallerSandbox.FirstInstallArguments("--token-stdin"), InstallerSandbox.Token + "\n").ExitCode.Should().Be(0);
        File.AppendAllText(_sandbox.ConfigFile, "\n");
        var before = File.ReadAllText(_sandbox.ConfigFile);

        var rerun = _sandbox.Install([]);

        rerun.ExitCode.Should().Be(0, rerun.All);
        File.ReadAllText(_sandbox.ConfigFile).Should().Be(before);
        _sandbox.Log().Split('\n').Count(l => l.StartsWith("argv:", StringComparison.Ordinal)).Should().Be(1);
    }

    [Fact]
    public void Uninstall_RemovesTheProgramFiles_AndPurgeAlsoTheConfigurationAndData()
    {
        _sandbox.Install(InstallerSandbox.FirstInstallArguments("--token-stdin"), InstallerSandbox.Token + "\n").ExitCode.Should().Be(0);

        var uninstall = DistributionTools.Run("bash", [Path.Combine(_sandbox.Package, "install.sh"), "--root", _sandbox.Root, "--uninstall"]);

        uninstall.ExitCode.Should().Be(0, uninstall.All);
        Directory.Exists(_sandbox.InstallDirectory).Should().BeFalse();
        File.Exists(_sandbox.UnitFile).Should().BeFalse();
        File.Exists(_sandbox.ConfigFile).Should().BeTrue("the identity and the configuration survive a plain uninstall");
        Directory.Exists(_sandbox.DataDirectory).Should().BeTrue();

        var purge = DistributionTools.Run("bash", [Path.Combine(_sandbox.Package, "install.sh"), "--root", _sandbox.Root, "--uninstall", "--purge"]);

        purge.ExitCode.Should().Be(0, purge.All);
        File.Exists(_sandbox.ConfigFile).Should().BeFalse();
        Directory.Exists(_sandbox.DataDirectory).Should().BeFalse();
    }

    public void Dispose() => _sandbox?.Dispose();
}
