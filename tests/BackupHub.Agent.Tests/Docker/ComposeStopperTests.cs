using BackupHub.Agent.Configuration;
using BackupHub.Agent.Docker;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BackupHub.Agent.Tests.Docker;

/// <summary>
/// Sub-step 06c (F04): the containers of a stopped Compose project start again after a success, a failure, a
/// cancellation (the agent stopping cancels the run), a stop longer than allowed, and after an agent killed meanwhile.
/// A fake <c>docker</c> records each call.
/// </summary>
public sealed class ComposeStopperTests : IDisposable
{
    public const string Project = "shop";
    public static readonly string Older = new('a', 64);
    public static readonly string Newer = new('b', 64);

    private readonly string _directory = Directory.CreateTempSubdirectory("bh-compose-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string CallsFile => Path.Combine(_directory, "docker-calls");

    private string DataDirectory => Path.Combine(_directory, "data");

    private string MarkerPath => Path.Combine(DataDirectory, ComposeStopper.FileName);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    /// <summary>
    /// A fake docker: <c>ps</c> lists the project's two containers (newest first, as Docker does), <c>stop</c> and
    /// <c>start</c> succeed unless told otherwise. Each call is one line: its arguments separated by spaces.
    /// </summary>
    internal static void FakeDocker(string directory, string callsFile, string running = "", bool failStop = false, bool failStart = false)
    {
        var listed = running.Length == 0 ? $"{Newer}\n{Older}" : running;
        FakeTool.Script(directory, "docker", $$"""
            echo "docker $*" >> '{{callsFile}}'
            case "$1" in
              ps) printf '%s\n' {{string.Join(' ', listed.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(id => $"'{id}'"))}};;
              stop) {{(failStop ? "echo 'Error response from daemon: boom' >&2; exit 1" : "exit 0")}};;
              start) {{(failStart ? "echo 'Error response from daemon: cannot start' >&2; exit 1" : "exit 0")}};;
            esac
            exit 0
            """);
    }

    private ComposeStopper Stopper(bool enabled = true, bool allowStop = true, bool inRegistry = true)
    {
        var options = new AgentOptions { DataDirectory = DataDirectory };
        options.Docker.Enabled = enabled;
        options.Docker.AllowStopContainers = allowStop;
        options.Docker.Path = Path.Combine(_directory, "docker");
        var wrapped = Options.Create(options);
        var registry = new DiscoveredContainers();
        if (inRegistry)
        {
            registry.Replace([], [new DiscoveredProject(Project, "/srv/shop")]);
        }

        return new ComposeStopper(wrapped, new DockerCli(wrapped), registry, NullLogger<ComposeStopper>.Instance) { RetryDelay = TimeSpan.FromMilliseconds(10) };
    }

    private string[] Calls() => File.Exists(CallsFile) ? File.ReadAllLines(CallsFile) : [];

    private static string[] ExpectedCycle() =>
    [
        $"docker ps --quiet --no-trunc --filter label=com.docker.compose.project={Project}",
        $"docker stop -t 10 {Newer} {Older}",
        $"docker start {Older} {Newer}",
    ];

    [Fact]
    public async Task AfterASuccess_TheStoppedContainers_StartAgain_OldestFirst()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "A shell script stands for docker.");
        FakeDocker(_directory, CallsFile);
        string[]? duringWork = null;

        var phase = await Stopper().RunStoppedAsync(Project, TimeSpan.FromMinutes(1), _ =>
        {
            duringWork = Calls();
            File.Exists(MarkerPath).Should().BeTrue("the ids are written before the stop");
            return Task.FromResult(42);
        }, Ct);

        phase.Should().Be(new StoppedPhase<int>(42, false, null, 2));
        duringWork.Should().Equal(ExpectedCycle()[..2]);
        Calls().Should().Equal(ExpectedCycle());
        File.Exists(MarkerPath).Should().BeFalse();
    }

    [Fact]
    public async Task AfterAFailure_TheContainersStartAgain_AndTheFailureGoesOn()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "A shell script stands for docker.");
        FakeDocker(_directory, CallsFile);

        var act = () => Stopper().RunStoppedAsync<int>(Project, TimeSpan.FromMinutes(1), _ => throw new InvalidOperationException("backup failed"), Ct);

        await act.Should().ThrowAsync<InvalidOperationException>();
        Calls().Should().Equal(ExpectedCycle());
        File.Exists(MarkerPath).Should().BeFalse();
    }

    [Fact]
    public async Task AfterACancellation_TheContainersStartAgain()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "A shell script stands for docker.");
        FakeDocker(_directory, CallsFile);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var act = () => Stopper().RunStoppedAsync(Project, TimeSpan.FromMinutes(1), async token =>
        {
            await cancellation.CancelAsync();
            await Task.Delay(Timeout.Infinite, token);
            return 0;
        }, cancellation.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        Calls().Should().Equal(ExpectedCycle());
    }

    [Fact]
    public async Task BeyondTheLongestStop_TheWorkIsCancelled_AndTheContainersStartAgain()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "A shell script stands for docker.");
        FakeDocker(_directory, CallsFile);

        var phase = await Stopper().RunStoppedAsync(Project, TimeSpan.FromMilliseconds(300), async token =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return 1;
        }, Ct);

        phase.Overran.Should().BeTrue();
        phase.Result.Should().Be(0);
        phase.RestartError.Should().BeNull();
        Calls().Should().Equal(ExpectedCycle());
    }

    [Fact]
    public async Task AFailedRestart_IsTriedTwice_AndReported()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "A shell script stands for docker.");
        FakeDocker(_directory, CallsFile, failStart: true);

        var phase = await Stopper().RunStoppedAsync(Project, TimeSpan.FromMinutes(1), _ => Task.FromResult(1), Ct);

        phase.RestartError.Should().Contain(Project).And.Contain("could not be started again");
        Calls().Count(c => c.StartsWith("docker start", StringComparison.Ordinal)).Should().Be(2);
        File.Exists(MarkerPath).Should().BeFalse("the failure is in the run and the journal");
    }

    [Fact]
    public async Task AFailedStop_StartsAgainWhatMayHaveStopped_AndThrows()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "A shell script stands for docker.");
        FakeDocker(_directory, CallsFile, failStop: true);
        var worked = false;

        var act = () => Stopper().RunStoppedAsync(Project, TimeSpan.FromMinutes(1), _ => Task.FromResult(worked = true), Ct);

        await act.Should().ThrowAsync<DockerException>();
        worked.Should().BeFalse();
        Calls().Should().Equal(ExpectedCycle());
    }

    [Fact]
    public async Task AProjectWithoutRunningContainer_IsNeitherStoppedNorStarted()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "A shell script stands for docker.");
        FakeTool.Script(_directory, "docker", $"echo \"docker $*\" >> '{CallsFile}'\nexit 0");

        var phase = await Stopper().RunStoppedAsync(Project, TimeSpan.FromMinutes(1), _ => Task.FromResult(7), Ct);

        phase.Should().Be(new StoppedPhase<int>(7, false, null, 0));
        Calls().Should().ContainSingle().Which.Should().StartWith("docker ps");
    }

    [Fact]
    public async Task AnAgentKilledWhileStopped_StartsTheContainersAgain_WhenItStarts()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "A shell script stands for docker.");
        FakeDocker(_directory, CallsFile);
        Directory.CreateDirectory(DataDirectory);
        await File.WriteAllTextAsync(MarkerPath, $$"""{"project":"{{Project}}","containerIds":["{{Newer}}","{{Older}}"]}""", Ct);

        await new ComposeRecovery(Stopper(enabled: false, allowStop: false)).StartAsync(Ct);

        Calls().Should().Equal($"docker start {Older} {Newer}");
        File.Exists(MarkerPath).Should().BeFalse();
    }

    [Theory]
    [InlineData("""{"project":"shop","containerIds":["$(reboot)"]}""")]
    [InlineData("""{"project":"; rm -rf /","containerIds":["aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"]}""")]
    [InlineData("not json")]
    public async Task AMalformedMarker_StartsNothing_AndIsRemoved(string content)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "A shell script stands for docker.");
        FakeDocker(_directory, CallsFile);
        Directory.CreateDirectory(DataDirectory);
        await File.WriteAllTextAsync(MarkerPath, content, Ct);

        await Stopper().RecoverAsync(Ct);

        Calls().Should().BeEmpty();
        File.Exists(MarkerPath).Should().BeFalse();
    }

    [Fact]
    public void WithoutTheLocalSwitches_OrOutsideTheRegistry_TheStopIsRefused()
    {
        Stopper(enabled: false).Refusal(Project, 600).Should().Contain("docker.allowStopContainers");
        Stopper(allowStop: false).Refusal(Project, 600).Should().Contain("docker.allowStopContainers");
        Stopper(inRegistry: false).Refusal(Project, 600).Should().Contain("discovery");
        Stopper().Refusal("; rm -rf /", 600).Should().Contain("invalid name");
        Stopper().Refusal(Project, 59).Should().Contain("60 to 21600");
        Stopper().Refusal(Project, 600).Should().BeNull();
    }

    [Fact]
    public async Task AnInvalidProjectName_NeverReachesDocker()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "A shell script stands for docker.");
        FakeDocker(_directory, CallsFile);

        var act = () => Stopper().RunStoppedAsync("x; docker rm -f $(docker ps -q)", TimeSpan.FromMinutes(1), _ => Task.FromResult(0), Ct);

        await act.Should().ThrowAsync<ArgumentException>();
        Calls().Should().BeEmpty();
    }
}
