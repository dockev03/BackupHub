using System.Diagnostics;
using BackupHub.Agent.Configuration;
using BackupHub.Agent.Tools;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BackupHub.Agent.Tests;

/// <summary>
/// Phase 02, sub-step 02b-1b: the versions of restic and rclone are detected; a missing or failing binary gives an
/// empty version, never an error.
/// </summary>
public sealed class ToolVersionDetectorTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _directory = Directory.CreateTempSubdirectory("bh-tools-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static ToolVersionDetector Detector(AgentOptions? options = null) =>
        new(Options.Create(options ?? new AgentOptions()), NullLogger<ToolVersionDetector>.Instance);

    [Theory]
    [InlineData("restic 0.18.0 compiled with go1.24.1 on linux/amd64\n", "0.18.0")]
    [InlineData("restic 0.17.3-dev (compiled manually) compiled with go1.23 on windows/amd64\r\n", "0.17.3-dev")]
    [InlineData("rclone 0.18.0\n", "")]
    [InlineData("", "")]
    public void ResticOutput_IsParsed(string output, string expected)
    {
        ToolVersionDetector.Parse(AgentTool.Restic, output).Should().Be(expected);
    }

    [Theory]
    [InlineData("rclone v1.71.0\n- os/version: debian 13 (64 bit)\n- go/version: go1.25.0\n", "1.71.0")]
    [InlineData("rclone v1.72.0-beta.9000.abc\r\n- os/type: windows\r\n", "1.72.0-beta.9000.abc")]
    [InlineData("rclone 1.71.0\n", "")]
    [InlineData("restic v1.71.0\n", "")]
    public void RcloneOutput_IsParsed(string output, string expected)
    {
        ToolVersionDetector.Parse(AgentTool.Rclone, output).Should().Be(expected);
    }

    [Fact]
    public void DefaultPath_IsNextToTheAgentExecutable()
    {
        var path = Detector().PathOf(AgentTool.Restic);

        Path.GetDirectoryName(path).Should().Be(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
        Path.GetFileNameWithoutExtension(path).Should().Be("restic");
    }

    [Fact]
    public void ConfiguredPath_IsUsed()
    {
        var options = new AgentOptions { RclonePath = Path.Combine(_directory, "rclone") };

        Detector(options).PathOf(AgentTool.Rclone).Should().Be(options.RclonePath);
    }

    [Fact]
    public async Task MissingBinary_GivesAnEmptyVersion()
    {
        (await Detector().DetectAsync(AgentTool.Restic, Path.Combine(_directory, "restic"), Ct)).Should().BeEmpty();
    }

    /// <summary>A shell script standing for the binary (Linux and macOS only: Windows does not run it).</summary>
    private string Script(string body)
    {
        var path = Path.Combine(_directory, "tool");
        File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }

        return path;
    }

    [Fact]
    public async Task Binary_IsRunWithTheVersionArgumentOnly()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        var path = Script("""[ "$#" -eq 1 ] && [ "$1" = version ] || exit 9; echo "restic 0.18.0 compiled with go1.24.1 on linux/amd64"; echo noise >&2""");

        (await Detector().DetectAsync(AgentTool.Restic, path, Ct)).Should().Be("0.18.0");
    }

    [Fact]
    public async Task FailingBinary_GivesAnEmptyVersion()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        var path = Script("echo 'rclone v1.71.0'; exit 3");

        (await Detector().DetectAsync(AgentTool.Rclone, path, Ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task HangingBinary_IsStoppedAfterTheTimeout()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        var path = Script("echo 'rclone v1.71.0'; sleep 60");
        var watch = Stopwatch.StartNew();

        var version = await Detector().DetectAsync(AgentTool.Rclone, path, Ct);

        version.Should().BeEmpty();
        watch.Elapsed.Should().BeLessThan(ToolVersionDetector.Timeout + TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task VerboseBinary_IsReadWithinBounds()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        var path = Script("echo 'rclone v1.71.0'; i=0; while [ $i -lt 2000 ]; do echo 'xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx'; i=$((i+1)); done");

        (await Detector().DetectAsync(AgentTool.Rclone, path, Ct)).Should().Be("1.71.0");
    }
}
