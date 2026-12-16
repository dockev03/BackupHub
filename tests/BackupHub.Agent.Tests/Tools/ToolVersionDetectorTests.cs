using BackupHub.Agent.Configuration;
using BackupHub.Agent.Tools;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BackupHub.Agent.Tests.Tools;

/// <summary>10c-3 (S5): the version probe of restic and rclone runs with an environment built from scratch.</summary>
public sealed class ToolVersionDetectorTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("bh-tools-").FullName;

    [Fact]
    public async Task VersionProbe_InheritsNothingFromTheService()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        const string Variable = "BACKUPHUB_TEST_SERVICE_SECRET";
        var restic = FakeTool.Script(_directory, "restic", $"if [ -n \"${{{Variable}}}\" ]; then echo leaked; else echo 'restic 0.18.0 compiled with go1.24'; fi");
        Environment.SetEnvironmentVariable(Variable, "inherited");
        try
        {
            var detector = new ToolVersionDetector(Options.Create(new AgentOptions()), NullLogger<ToolVersionDetector>.Instance);

            var version = await detector.DetectAsync(AgentTool.Restic, restic, TestContext.Current.CancellationToken);

            version.Should().Be("0.18.0");
        }
        finally
        {
            Environment.SetEnvironmentVariable(Variable, null);
        }
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
