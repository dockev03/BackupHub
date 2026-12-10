using System.Diagnostics;
using BackupHub.Agent.Processes;

namespace BackupHub.Agent.Tests.Processes;

/// <summary>
/// Phase 04, sub-step 04a-2: the first child-process launcher of the agent. No shell, an environment built from
/// nothing, bounded outputs, killed on timeout or cancellation.
/// </summary>
public sealed class ChildProcessRunnerTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _directory = Directory.CreateTempSubdirectory("bh-proc-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static ChildProcessStart Start(string path, IReadOnlyList<string>? arguments = null, IReadOnlyDictionary<string, string>? environment = null, TimeSpan? timeout = null) =>
        new(path, arguments ?? [], environment ?? new Dictionary<string, string>(), timeout ?? TimeSpan.FromSeconds(10));

    [Fact]
    public async Task Arguments_ArePassedAsIs_WithoutAShell()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        var marker = Path.Combine(_directory, "injected");
        var path = FakeTool.Script(_directory, "tool", """printf '%s\n' "$@" """);
        string[] arguments = ["a b", $"; touch {marker}", $"$(touch {marker})", "`id`", "*", "--x=\"y\""];

        var result = await ChildProcessRunner.RunAsync(Start(path, arguments), Ct);

        result.ExitCode.Should().Be(0);
        result.StandardOutput.TrimEnd('\n').Split('\n').Should().Equal(arguments);
        File.Exists(marker).Should().BeFalse();
    }

    [Fact]
    public async Task Environment_IsExactlyTheOneGiven()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        var path = FakeTool.Script(_directory, "tool", "export -p");

        var result = await ChildProcessRunner.RunAsync(Start(path, environment: new Dictionary<string, string> { ["ONLY_THIS"] = "1" }), Ct);

        var names = FakeTool.ExportedNames(result.StandardOutput);
        // dash adds PWD itself; nothing comes from the test process (PATH, HOME...).
        names.Should().BeEquivalentTo(["ONLY_THIS", "PWD"]);
        Environment.GetEnvironmentVariable("PATH").Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task Outputs_AreBounded_KeepingTheirEnd()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        // About 200 KB on each output, then a last line.
        var path = FakeTool.Script(_directory, "tool", """
            i=0
            while [ $i -lt 2000 ]; do
              printf '%0100d\n' $i
              printf '%0100d\n' $i >&2
              i=$((i+1))
            done
            echo last-out
            echo last-err >&2
            exit 3
            """);

        var result = await ChildProcessRunner.RunAsync(Start(path), Ct);

        result.ExitCode.Should().Be(3);
        result.TimedOut.Should().BeFalse();
        result.StandardOutput.Length.Should().Be(ChildProcessRunner.MaxOutputLength);
        result.StandardError.Length.Should().Be(ChildProcessRunner.MaxOutputLength);
        result.StandardOutput.Should().EndWith("last-out\n");
        result.StandardError.Should().EndWith("last-err\n");
    }

    [Fact]
    public async Task AHangingProcess_IsKilledAfterTheTimeout()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        var path = FakeTool.Script(_directory, "tool", "echo started; /bin/sleep 60");
        var watch = Stopwatch.StartNew();

        var result = await ChildProcessRunner.RunAsync(Start(path, timeout: TimeSpan.FromSeconds(1)), Ct);

        result.TimedOut.Should().BeTrue();
        result.StandardOutput.Should().Be("started\n");
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Cancellation_KillsTheProcess()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        var path = FakeTool.Script(_directory, "tool", "/bin/sleep 60");
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cancel.CancelAfter(TimeSpan.FromMilliseconds(300));
        var watch = Stopwatch.StartNew();

        var act = () => ChildProcessRunner.RunAsync(Start(path), cancel.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task AMissingBinary_CannotBeStarted()
    {
        var act = () => ChildProcessRunner.RunAsync(Start(Path.Combine(_directory, "missing")), Ct);

        await act.Should().ThrowAsync<ChildProcessStartException>();
    }

    [Fact]
    public void TheStart_NeverShowsItsEnvironment()
    {
        var start = Start("/bin/tool", environment: new Dictionary<string, string> { ["SECRET"] = "hunter2-hunter2" });

        start.ToString().Should().NotContain("hunter2");
    }

    [Fact]
    public async Task OutputLines_AreHandedOver_AsTheyCome_AndBounded()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        var path = FakeTool.Script(_directory, "tool", "printf 'one\\r\\ntwo\\n\\nlast'; printf '%070000d\\n' 0");
        var lines = new List<string>();

        var result = await ChildProcessRunner.RunAsync(Start(path) with { OnOutputLine = lines.Add }, Ct);

        result.ExitCode.Should().Be(0);
        lines.Should().HaveCount(4);
        lines.Take(3).Should().Equal("one", "two", string.Empty);
        lines[3].Should().StartWith("last0").And.HaveLength(ChildProcessRunner.MaxLineLength);
    }
}
