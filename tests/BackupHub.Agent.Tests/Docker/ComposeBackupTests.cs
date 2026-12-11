using BackupHub.Agent.Browsing;
using BackupHub.Agent.Configuration;
using BackupHub.Agent.Docker;
using BackupHub.Agent.Jobs;
using BackupHub.Agent.Tests.Jobs;
using BackupHub.Agent.Tools;
using BackupHub.Contracts.V1;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BackupHub.Agent.Tests.Docker;

/// <summary>
/// Sub-step 06c: a Compose project source (F05) is its folder from the agent's registry, within the roots, in its own
/// snapshot; a job that stops its project (F04) backs up its files between <c>docker stop</c> and <c>docker start</c>,
/// and starts the containers again on failure and cancellation. Everything is checked before the secrets.
/// </summary>
public sealed class ComposeBackupTests : IDisposable
{
    private static readonly Guid JobId = Guid.Parse("0193c6a4-0000-7000-8000-000000000c11");
    private static readonly Guid RunId = Guid.Parse("0193c6a4-0000-7000-8000-000000000c22");

    private readonly string _directory = Directory.CreateTempSubdirectory("bh-compose-run-").FullName;

    public ComposeBackupTests()
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(Path.Combine(Folder, "compose.yml"), "services: {}");
        FakeTool.Script(_directory, "rclone", "exit 0");
        ComposeStopperTests.FakeDocker(_directory, CallsFile);
        FakeRestic();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Root => Path.Combine(_directory, "root");

    private string Folder => Path.Combine(Root, "stacks", ComposeStopperTests.Project);

    private string DataDirectory => Path.Combine(_directory, "data");

    /// <summary>docker and restic write their calls in the same file: the order is the one of the run.</summary>
    private string CallsFile => Path.Combine(_directory, "calls");

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private void FakeRestic(string backup = "") => FakeTool.Script(_directory, "restic", $$"""
        cmd=""
        for a in "$@"; do
          case "$a" in snapshots|init|backup|forget) [ -z "$cmd" ] && cmd="$a";; esac
        done
        echo "restic $*" >> '{{CallsFile}}'
        case "$cmd" in
          snapshots|forget) exit 0;;
          backup)
            {{backup}}
            echo '{{ResticOutputTests.SummaryLine}}'
            exit 0;;
        esac
        exit 1
        """);

    private BackupExecutor Executor(bool enabled = true, bool allowStop = true, string? workingDir = null, bool withRegistry = true)
    {
        var options = new AgentOptions
        {
            DataDirectory = DataDirectory,
            ResticPath = Path.Combine(_directory, "restic"),
            RclonePath = Path.Combine(_directory, "rclone"),
        };
        options.Docker.Enabled = enabled;
        options.Docker.AllowStopContainers = allowStop;
        options.Docker.Path = Path.Combine(_directory, "docker");
        var wrapped = Options.Create(options);
        var registry = new DiscoveredContainers();
        if (withRegistry)
        {
            registry.Replace([], [new DiscoveredProject(ComposeStopperTests.Project, workingDir ?? Folder)]);
        }

        var stopper = new ComposeStopper(wrapped, new DockerCli(wrapped), registry, NullLogger<ComposeStopper>.Instance);
        var guard = new PathGuard([Root], BrowsingExclusions.Default(DataDirectory));
        return new BackupExecutor(
            wrapped, new ToolVersionDetector(wrapped, NullLogger<ToolVersionDetector>.Instance), guard, NullLogger<BackupExecutor>.Instance, null, registry, stopper);
    }

    private static BackupRequest ComposeRequest(bool includeEnvFiles = true, DockerConsistency? consistency = null) =>
        new(JobId, RunId, [], ["*.tmp"], 128)
        {
            ComposeSources = [new ComposeProjectSource { Project = ComposeStopperTests.Project, IncludeEnvFiles = includeEnvFiles }],
            DockerConsistency = consistency,
        };

    private static DockerConsistency Stop(uint seconds = 600) => new() { Project = ComposeStopperTests.Project, MaxStopSeconds = seconds };

    private string[] Calls() => File.Exists(CallsFile) ? File.ReadAllLines(CallsFile) : [];

    [Fact]
    public async Task AComposeSource_IsItsRegistryFolder_InItsOwnTaggedSnapshot()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");

        var outcome = await Executor().RunAsync(ComposeRequest(), new CountingSecrets(), null, Ct);

        outcome.Succeeded.Should().BeTrue(outcome.ErrorMessage);
        outcome.Summary!.SnapshotId.Should().Be(ResticOutputTests.SnapshotId);
        var backup = Calls().Single(c => c.Contains(" backup ", StringComparison.Ordinal));
        backup.Should().EndWith(
            $"backup --tag bh-job:{JobId:D} --tag bh-compose:{ComposeStopperTests.Project} --exclude={DataDirectory} --limit-upload=128 --exclude=*.tmp -- {Folder}");
        Calls().Should().NotContain(c => c.StartsWith("docker", StringComparison.Ordinal), "a source alone stops nothing");
    }

    [Fact]
    public async Task WithoutEnvFiles_TheEnvFilesOfTheFolder_AreLeftOut()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");

        var outcome = await Executor().RunAsync(ComposeRequest(includeEnvFiles: false), new CountingSecrets(), null, Ct);

        outcome.Succeeded.Should().BeTrue(outcome.ErrorMessage);
        Calls().Single(c => c.Contains(" backup ", StringComparison.Ordinal)).Should().Contain(
            $"--exclude={Folder}/**/.env --exclude={Folder}/**/.env.* -- {Folder}");
    }

    [Fact]
    public async Task WhenTheProjectIsStopped_TheFilesAreBackedUp_BetweenStopAndStart()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");

        var outcome = await Executor().RunAsync(ComposeRequest(consistency: Stop()), new CountingSecrets(), null, Ct);

        outcome.Succeeded.Should().BeTrue(outcome.ErrorMessage);
        Calls().Select(c => c.Split(' ')[0] + " " + (c.StartsWith("docker", StringComparison.Ordinal) ? c.Split(' ')[1] : c.Contains(" backup ", StringComparison.Ordinal) ? "backup" : "snapshots"))
            .Should().Equal("restic snapshots", "docker ps", "docker stop", "restic backup", "docker start");
    }

    [Fact]
    public async Task AFailedBackupWhileStopped_StartsTheContainersAgain_AndFailsTheRun()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        FakeRestic("echo 'Fatal: unable to save snapshot' >&2; exit 1");

        var outcome = await Executor().RunAsync(ComposeRequest(consistency: Stop()), new CountingSecrets(), null, Ct);

        outcome.Succeeded.Should().BeFalse();
        outcome.Failure.Should().Be(BackupFailure.Restic);
        Calls().Last().Should().StartWith("docker start");
    }

    [Fact]
    public async Task ACancelledBackupWhileStopped_StartsTheContainersAgain()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        FakeRestic($"echo started > '{_directory}/started'; /bin/sleep 30");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var executor = Executor();
        var run = executor.RunAsync(ComposeRequest(consistency: Stop()), new CountingSecrets(), null, cancellation.Token);
        var waited = 0;
        while (!File.Exists(Path.Combine(_directory, "started")) && waited++ < 200)
        {
            await Task.Delay(50, Ct);
        }

        await cancellation.CancelAsync();

        await ((Func<Task>)(() => run)).Should().ThrowAsync<OperationCanceledException>();
        Calls().Last().Should().StartWith("docker start");
    }

    [Fact]
    public async Task AFailedRestart_FailsTheRun_EvenAfterASuccessfulBackup()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        ComposeStopperTests.FakeDocker(_directory, CallsFile, failStart: true);
        var options = Executor();

        var outcome = await options.RunAsync(ComposeRequest(consistency: Stop()), new CountingSecrets(), null, Ct);

        outcome.Succeeded.Should().BeFalse();
        outcome.Failure.Should().Be(BackupFailure.DockerStop);
        outcome.ErrorMessage.Should().Contain("could not be started again");
    }

    [Fact]
    public async Task WithoutAllowStopContainers_TheRunIsRefused_BeforeAnySecret()
    {
        var secrets = new CountingSecrets();

        var outcome = await Executor(allowStop: false).RunAsync(ComposeRequest(consistency: Stop()), secrets, null, Ct);

        outcome.Failure.Should().Be(BackupFailure.DockerRefused);
        outcome.ErrorMessage.Should().Contain("docker.allowStopContainers");
        secrets.Calls.Should().Be(0);
        Calls().Should().BeEmpty();
    }

    [Fact]
    public async Task WithoutTheDockerIntegration_AComposeSource_IsRefused_BeforeAnySecret()
    {
        var secrets = new CountingSecrets();

        var outcome = await Executor(enabled: false, allowStop: false).RunAsync(ComposeRequest(), secrets, null, Ct);

        outcome.Failure.Should().Be(BackupFailure.DockerRefused);
        outcome.ErrorMessage.Should().Contain("docker.enabled");
        secrets.Calls.Should().Be(0);
    }

    [Fact]
    public async Task AProjectOutsideTheLastDiscovery_IsRefused_BeforeAnySecret()
    {
        var secrets = new CountingSecrets();

        var outcome = await Executor(withRegistry: false).RunAsync(ComposeRequest(), secrets, null, Ct);
        var stopped = await Executor(withRegistry: false).RunAsync(new BackupRequest(JobId, RunId, [Folder], []) { DockerConsistency = Stop() }, secrets, null, Ct);

        outcome.ErrorMessage.Should().Contain("discovery");
        stopped.ErrorMessage.Should().Contain("discovery");
        secrets.Calls.Should().Be(0);
        Calls().Should().BeEmpty();
    }

    [Fact]
    public async Task AFolderOutsideTheRoots_IsRefused_BeforeAnySecret()
    {
        var secrets = new CountingSecrets();
        var outside = Path.Combine(_directory, "elsewhere");
        Directory.CreateDirectory(outside);

        var outcome = await Executor(workingDir: outside).RunAsync(ComposeRequest(), secrets, null, Ct);

        outcome.Failure.Should().Be(BackupFailure.DockerRefused);
        outcome.ErrorMessage.Should().Contain("refused by the agent");
        secrets.Calls.Should().Be(0);
    }

    [Fact]
    public async Task AFolderWithAPatternCharacter_CannotLeaveItsEnvFilesOut()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "'*' is not a valid file name character under Windows.");
        var odd = Path.Combine(Root, "st*cks");
        Directory.CreateDirectory(odd);
        var secrets = new CountingSecrets();

        var outcome = await Executor(workingDir: odd).RunAsync(ComposeRequest(includeEnvFiles: false), secrets, null, Ct);
        var included = await Executor(workingDir: odd).RunAsync(ComposeRequest(), new CountingSecrets(), null, Ct);

        outcome.ErrorMessage.Should().Contain("pattern character");
        secrets.Calls.Should().Be(0);
        included.Succeeded.Should().BeTrue(included.ErrorMessage);
    }

    [Fact]
    public async Task AMaliciousProjectName_IsRefused_WithoutBeingEchoed()
    {
        var secrets = new CountingSecrets();
        var request = new BackupRequest(JobId, RunId, [], [])
        {
            ComposeSources = [new ComposeProjectSource { Project = "x; rm -rf / $(id)" }],
        };

        var outcome = await Executor().RunAsync(request, secrets, null, Ct);

        outcome.Failure.Should().Be(BackupFailure.DockerRefused);
        outcome.ErrorMessage.Should().NotContain("rm -rf");
        secrets.Calls.Should().Be(0);
    }

    private sealed class CountingSecrets : IJobSecretsClient
    {
        public int Calls { get; private set; }

        public Task<GetJobSecretsResponse> GetAsync(Guid jobId, Guid runId, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(JobSecretsTests.Valid());
        }
    }
}
