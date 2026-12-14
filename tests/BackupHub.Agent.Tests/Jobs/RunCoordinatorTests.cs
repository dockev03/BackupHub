using System.Collections.Concurrent;
using System.Diagnostics;
using BackupHub.Agent.Browsing;
using BackupHub.Agent.Configuration;
using BackupHub.Agent.Databases;
using BackupHub.Agent.Destinations;
using BackupHub.Agent.Docker;
using BackupHub.Agent.Jobs;
using BackupHub.Agent.Restores;
using BackupHub.Agent.Tests.Databases;
using BackupHub.Agent.Tests.Restores;
using BackupHub.Agent.Tools;
using BackupHub.Contracts.V1;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BackupHub.Agent.Tests.Jobs;

/// <summary>
/// Phase 04, sub-step 04c-2: <c>RunJobNow</c> and <c>CancelRun</c> routed by the dispatcher to a single run, answered
/// at once; <c>ERROR_BUSY</c> while a run is in progress; STARTED, PROGRESS (at most once per second), then
/// SUCCEEDED, FAILED or CANCELLED on the stream; cancellation by <c>SIGINT</c>, then kill after the grace period.
/// A fake restic stands for the real one.
/// </summary>
public sealed class RunCoordinatorTests : IAsyncDisposable
{
    private static readonly Guid JobId = Guid.Parse("0193c6a4-0000-7000-8000-000000000011");

    private readonly string _directory = Directory.CreateTempSubdirectory("bh-run-").FullName;
    private readonly JobEventOutbox _events = new(NullLogger<JobEventOutbox>.Instance);
    private readonly JobLocalState _history = new();
    private readonly ConcurrentQueue<JobEvent> _sent = new();
    private readonly CancellationTokenSource _connection = new();
    private readonly DestinationTester _tester;
    private readonly Task _pump;
    private readonly RunCoordinator _runs;
    private readonly CommandDispatcher _dispatcher;
    private readonly AgentOptions _options;

    public RunCoordinatorTests() : this(TimeSpan.FromSeconds(10))
    {
    }

    private RunCoordinatorTests(TimeSpan grace)
    {
        Directory.CreateDirectory(Path.Combine(Root, "docs"));
        FakeTool.Script(_directory, "rclone", "exit 0");
        var options = Options.Create(new AgentOptions
        {
            DataDirectory = Path.Combine(_directory, "data"),
            ResticPath = Path.Combine(_directory, "restic"),
            RclonePath = Path.Combine(_directory, "rclone"),
        });
        var tools = new ToolVersionDetector(options, NullLogger<ToolVersionDetector>.Instance);
        var guard = new PathGuard([Root], BrowsingExclusions.Default(options.Value.DataDirectory));
        _options = options.Value;
        var executor = new BackupExecutor(options, tools, guard, NullLogger<BackupExecutor>.Instance) { StopGracePeriod = grace };
        var hooks = new HookRunner(options, NullLogger<HookRunner>.Instance) { StopGracePeriod = grace };
        _runs = new RunCoordinator(executor, hooks, _events, _history, TimeProvider.System, NullLogger<RunCoordinator>.Instance);
        _tester = new DestinationTester(options, tools, NullLogger<DestinationTester>.Instance);
        var stats = new RepositoryStatsProbe(options, tools, _runs, NullLogger<RepositoryStatsProbe>.Instance);
        var docker = new DockerCli(options);
        var restorer = new DatabaseRestorer(
            options,
            tools,
            new DatabaseDumper(options, docker, new DiscoveredContainers(), new DatabaseTools(options), NullLogger<DatabaseDumper>.Instance),
            NullLogger<DatabaseRestorer>.Instance);
        _dispatcher = new CommandDispatcher(new DirectoryLister(guard), _tester, _runs, new ScheduleState(), stats, new DockerDiscoverer(options, docker, new DiscoveredContainers(), NullLogger<DockerDiscoverer>.Instance), NullLogger<CommandDispatcher>.Instance, restorer,
            fileRestorer: new FileRestorer(options, tools, TimeProvider.System, NullLogger<FileRestorer>.Instance),
            maintenance: new BackupHub.Agent.Maintenance.MaintenanceRunner(options, tools, guard, TimeProvider.System, NullLogger<BackupHub.Agent.Maintenance.MaintenanceRunner>.Instance));
        _pump = _events.PumpAsync(
            (message, _) =>
            {
                _sent.Enqueue(message.JobEvent);
                return Task.CompletedTask;
            },
            _connection.Token);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Root => Path.Combine(_directory, "root");

    private string Started => Path.Combine(_directory, "started");

    private string Interrupted => Path.Combine(_directory, "interrupted");

    public async ValueTask DisposeAsync()
    {
        await _runs.StopAsync(Ct);
        await _connection.CancelAsync();
        await _pump;
        _dispatcher.Dispose();
        _runs.Dispose();
        _tester.Dispose();
        _events.Dispose();
        _connection.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    private string ForgetCalls => Path.Combine(_directory, "forget-calls");

    /// <summary>A fake restic: the repository exists, <c>backup</c> runs <paramref name="backup"/>, <c>forget</c> records its arguments.</summary>
    private void FakeRestic(string backup) =>
        FakeTool.Script(_directory, "restic", $$"""
            for a in "$@"; do
              case "$a" in
                snapshots) exit 0;;
                forget) echo "$@" >> "{{ForgetCalls}}"; exit 0;;
                backup)
                  {{backup}}
                  ;;
              esac
            done
            exit 1
            """);

    /// <summary>Waits in the background, as restic does, and leaves on <c>SIGINT</c> after cleaning up.</summary>
    private string LongBackup => $$"""
        trap 'echo interrupted > "{{Interrupted}}"; kill $pid; exit 130' INT
        /bin/sleep 30 >/dev/null 2>&1 &
        pid=$!
        echo started > "{{Started}}"
        wait $pid
        exit 0
        """;

    private static ServerMessage RunJobNow(JobDefinition? job, string correlationId = "run-1") =>
        new() { CorrelationId = correlationId, RunJobNow = new RunJobNow { Job = job } };

    private JobDefinition Job(bool enabled = true, string? jobId = null, string? source = null) => new()
    {
        JobId = jobId ?? JobId.ToString("D"),
        Name = "Documents",
        Enabled = enabled,
        Sources = { new JobSource { Path = new PathSource { Path = source ?? Path.Combine(Root, "docs") } } },
        Excludes = { "*.tmp" },
        DestinationId = Guid.NewGuid().ToString("D"),
    };

    private static ServerMessage CancelRun(string runId) => new() { CorrelationId = "cancel-1", CancelRun = new CancelRun { RunId = runId } };

    private async Task<CommandResponse> Handle(ServerMessage message, IJobSecretsClient? secrets = null) =>
        (await _dispatcher.HandleAsync(message, new NoDestinationSecrets(), secrets ?? new FakeJobSecrets(), Ct))!;

    private async Task<Guid> StartAsync(IJobSecretsClient? secrets = null, JobDefinition? job = null)
    {
        var response = await Handle(RunJobNow(job ?? Job()), secrets);
        response.Status.Should().Be(ResponseStatus.Ok, response.Message);
        response.ResultCase.Should().Be(CommandResponse.ResultOneofCase.RunAccepted);
        return Guid.Parse(response.RunAccepted.RunId);
    }

    private async Task<List<JobEvent>> FinishedRunAsync()
    {
        await _runs.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(20), Ct);
        await EventuallyAsync(() => _sent.Any(e => e.Type is JobEventType.Succeeded or JobEventType.Failed or JobEventType.Cancelled));
        return [.. _sent];
    }

    private static async Task EventuallyAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            DateTime.UtcNow.Should().BeBefore(deadline, "the condition should be met within 10 s");
            await Task.Delay(20, Ct);
        }
    }

    [Fact]
    public async Task RunJobNow_IsAcceptedAtOnce_ThenStartedProgressAndSucceededReachTheStream()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        FakeRestic($"""
            echo '{ResticOutputTests.StatusLine}'
            echo '{ResticOutputTests.StatusLine}'
            echo '{ResticOutputTests.StatusLine}'
            echo '{ResticOutputTests.SummaryLine}'
            exit 0
            """);
        var secrets = new FakeJobSecrets();

        var runId = await StartAsync(secrets);
        var events = await FinishedRunAsync();

        runId.Version.Should().Be(7);
        secrets.Calls.Should().Equal((JobId, runId));
        events.Select(e => e.Type).Should().Equal(JobEventType.Started, JobEventType.Progress, JobEventType.Succeeded);
        events.Should().AllSatisfy(e =>
        {
            e.RunId.Should().Be(runId.ToString("D"));
            e.JobId.Should().Be(JobId.ToString("D"));
            e.Trigger.Should().Be(RunTrigger.Manual);
            e.TimestampUnixMs.Should().BePositive();
        });
        events[1].Progress.Should().Be(new ProgressInfo
        {
            PercentDone = 0.3,
            FilesDone = 3,
            TotalFiles = 10,
            BytesDone = 300,
            TotalBytes = 1000,
            ErrorCount = 1,
            SecondsElapsed = 3,
            SecondsRemaining = 7,
        });
        events[2].Summary.SnapshotId.Should().Be(ResticOutputTests.SnapshotId);
        events[2].Summary.DataAddedBytes.Should().Be(4096);
        events[2].Summary.DurationMs.Should().Be(1500);
        events[2].ErrorMessage.Should().BeEmpty();
        _runs.RunningRunId.Should().BeNull();
    }

    private static string SucceedingBackup => $"""
        echo '{ResticOutputTests.SummaryLine}'
        exit 0
        """;

    private async Task<List<string>> RunTwiceAsync(JobDefinition job)
    {
        for (var i = 0; i < 2; i++)
        {
            _sent.Clear();
            await StartAsync(job: job);
            (await FinishedRunAsync()).Last().Type.Should().Be(JobEventType.Succeeded);
        }

        return File.Exists(ForgetCalls) ? [.. await File.ReadAllLinesAsync(ForgetCalls, Ct)] : [];
    }

    [Fact]
    public async Task AWeeklyPrune_IsDoneOnce_ThenWaitsAWeek_AndTheSuccessIsRecorded()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        FakeRestic(SucceedingBackup);
        var job = Job();
        job.Retention = new RetentionPolicy { KeepLast = 2, PruneMode = PruneMode.Weekly };

        var forgets = await RunTwiceAsync(job);

        forgets.Should().HaveCount(2);
        forgets[0].Should().EndWith("--keep-last=2 --keep-within=7d --prune");
        forgets[1].Should().EndWith("--keep-last=2 --keep-within=7d", "pruned less than a week ago");
        var history = _history.Get(JobId)!;
        history.LastSuccess.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromSeconds(30));
        history.LastPrune.Should().BeBefore(history.LastSuccess!.Value);
    }

    [Fact]
    public async Task APruneOnEachRun_IsDoneEveryTime_AndNoPolicyForgetsNothing()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        FakeRestic(SucceedingBackup);
        var job = Job();
        job.Retention = new RetentionPolicy { KeepDaily = 7, PruneMode = PruneMode.EachRun };

        (await RunTwiceAsync(job)).Should().AllSatisfy(f => f.Should().EndWith("--keep-daily=7 --keep-within=7d --prune"));

        File.Delete(ForgetCalls);
        (await RunTwiceAsync(Job())).Should().BeEmpty("no retention: everything is kept");
    }

    [Fact]
    public async Task TheJobsUploadLimit_IsWorkedOutAtTheStart_AndGivenToRestic()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        var arguments = Path.Combine(_directory, "backup-arguments");
        FakeRestic($"""
            echo "$@" > "{arguments}"
            echo '{ResticOutputTests.SummaryLine}'
            exit 0
            """);
        var job = Job();
        job.Bandwidth = new BandwidthLimit { DefaultKibPerSecond = 1536, TimeZone = "Europe/Paris" };

        await StartAsync(job: job);
        await FinishedRunAsync();

        (await File.ReadAllTextAsync(arguments, Ct)).Should().Contain("--limit-upload=1536");
    }

    [Fact]
    public async Task AJobWithoutLimit_GivesResticNoLimit()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        var arguments = Path.Combine(_directory, "backup-arguments");
        FakeRestic($"""
            echo "$@" > "{arguments}"
            echo '{ResticOutputTests.SummaryLine}'
            exit 0
            """);

        await StartAsync();
        await FinishedRunAsync();

        (await File.ReadAllTextAsync(arguments, Ct)).Should().NotContain("--limit-upload");
    }

    [Fact]
    public async Task ASecondRun_IsBusy_AndCancelRun_StopsResticWithSigint()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        FakeRestic(LongBackup);
        var runId = await StartAsync();
        await EventuallyAsync(() => File.Exists(Started));

        _runs.RunningRunId.Should().Be(runId);
        var busy = await Handle(RunJobNow(Job(), "run-2"));
        busy.Status.Should().Be(ResponseStatus.ErrorBusy);
        busy.CorrelationId.Should().Be("run-2");
        (await Handle(CancelRun(Guid.CreateVersion7().ToString("D")))).Status.Should().Be(ResponseStatus.ErrorNotFound);

        var watch = Stopwatch.StartNew();
        var cancelled = await Handle(CancelRun(runId.ToString("D")));
        var events = await FinishedRunAsync();

        cancelled.Status.Should().Be(ResponseStatus.Ok);
        cancelled.ResultCase.Should().Be(CommandResponse.ResultOneofCase.Ack);
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(8), "restic left on SIGINT, before the grace period");
        File.Exists(Interrupted).Should().BeTrue("restic was interrupted, not killed");
        events.Select(e => e.Type).Should().Equal(JobEventType.Started, JobEventType.Cancelled);
        _runs.RunningRunId.Should().BeNull();
        (await Handle(CancelRun(runId.ToString("D")))).Status.Should().Be(ResponseStatus.ErrorNotFound);
    }

    [Fact]
    public async Task ARestic_ThatIgnoresSigint_IsKilledAfterTheGracePeriod()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        await using var test = new RunCoordinatorTests(TimeSpan.FromMilliseconds(500));
        test.FakeRestic($$"""
            trap '' INT
            echo started > "{{test.Started}}"
            /bin/sleep 30
            exit 0
            """);
        var runId = await test.StartAsync();
        await EventuallyAsync(() => File.Exists(test.Started));

        var watch = Stopwatch.StartNew();
        (await test.Handle(CancelRun(runId.ToString("D")))).Status.Should().Be(ResponseStatus.Ok);
        var events = await test.FinishedRunAsync();

        watch.Elapsed.Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(400)).And.BeLessThan(TimeSpan.FromSeconds(10));
        events.Select(e => e.Type).Should().Equal(JobEventType.Started, JobEventType.Cancelled);
    }

    [Fact]
    public async Task StoppingTheAgent_CancelsTheRunInProgress_AndRefusesNewOnes()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        FakeRestic(LongBackup);
        await StartAsync();
        await EventuallyAsync(() => File.Exists(Started));

        await _runs.StopAsync(Ct);
        var events = await FinishedRunAsync();

        events.Select(e => e.Type).Should().Equal(JobEventType.Started, JobEventType.Cancelled);
        (await Handle(RunJobNow(Job(), "run-2"))).Status.Should().Be(ResponseStatus.ErrorBusy);
    }

    [Fact]
    public async Task RefusedSecrets_EndTheRunWithFailed_AndAMessageWithoutSecret()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        FakeRestic("exit 0");

        await StartAsync(new FakeJobSecrets(new RpcException(new Status(StatusCode.PermissionDenied, "No."))));
        var events = await FinishedRunAsync();

        events.Select(e => e.Type).Should().Equal(JobEventType.Started, JobEventType.Failed);
        events[1].ErrorMessage.Should().Contain("PermissionDenied");
        events[1].Summary.Should().BeNull();
    }

    [Fact]
    public async Task ASourceOutsideTheRoots_EndsTheRunWithFailed_BeforeAnySecretIsAskedFor()
    {
        FakeRestic("exit 0");
        var secrets = new FakeJobSecrets();
        var outside = Path.Combine(_directory, "outside");
        Directory.CreateDirectory(outside);

        await StartAsync(secrets, Job(source: outside));
        var events = await FinishedRunAsync();

        events.Select(e => e.Type).Should().Equal(JobEventType.Started, JobEventType.Failed);
        events[1].ErrorMessage.Should().StartWith("Source refused by the agent");
        secrets.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task ASourceOfAnUnknownKind_EndsTheRunWithFailed_BeforeAnySecretIsAskedFor()
    {
        FakeRestic("exit 0");
        var secrets = new FakeJobSecrets();
        var job = Job();
        job.Sources.Add(new JobSource());

        await StartAsync(secrets, job);
        var events = await FinishedRunAsync();

        events.Select(e => e.Type).Should().Equal(JobEventType.Started, JobEventType.Failed);
        events[1].ErrorMessage.Should().Contain("does not support");
        secrets.Calls.Should().BeEmpty();
    }

    private string BackupCalls => Path.Combine(_directory, "backup-calls");

    private string PostHookEnvironment => Path.Combine(_directory, "post-hook-environment");

    /// <summary>A fake restic whose backup succeeds and leaves a trace.</summary>
    private void TracedRestic() => FakeRestic($"""
        echo backup >> "{BackupCalls}"
        echo '{ResticOutputTests.SummaryLine}'
        exit 0
        """);

    /// <summary>Declares a hook in the local options: a script in the test folder, as <c>agent.json</c> would.</summary>
    private void Hook(string name, string body, int timeoutSeconds = 30) =>
        _options.Hooks[name] = new AgentHookOptions { Command = FakeTool.Script(_directory, name, body), TimeoutSeconds = timeoutSeconds };

    /// <summary>A post-hook that writes its whole environment, then exits with <paramref name="exitCode"/>.</summary>
    private void RecordingPostHook(int exitCode = 0) => Hook("restart-stack", $"""
        export -p > "{PostHookEnvironment}"
        exit {exitCode}
        """);

    private JobDefinition JobWithHooks(string preHook = "", string postHook = "", bool continueOnFailure = false)
    {
        var job = Job();
        job.PreHook = preHook;
        job.PostHook = postHook;
        job.ContinueOnPreHookFailure = continueOnFailure;
        return job;
    }

    private async Task<Dictionary<string, string>> PostHookVariablesAsync()
    {
        var exported = await File.ReadAllTextAsync(PostHookEnvironment, Ct);
        return System.Text.RegularExpressions.Regex.Matches(exported, "^export (?<name>[A-Za-z_][A-Za-z0-9_]*)='?(?<value>[^'\\n]*)'?$", System.Text.RegularExpressions.RegexOptions.Multiline)
            .ToDictionary(m => m.Groups["name"].Value, m => m.Groups["value"].Value, StringComparer.Ordinal);
    }

    [Fact]
    public async Task AFailedPreHook_FailsTheRunWithoutBackup_AndThePostHookStillRunsWithFailed()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        TracedRestic();
        Hook("stop-stack", """
            echo "stopping the stack"
            echo "the stack is busy" >&2
            exit 3
            """);
        RecordingPostHook();
        var secrets = new FakeJobSecrets();

        var runId = await StartAsync(secrets, JobWithHooks("stop-stack", "restart-stack"));
        var events = await FinishedRunAsync();

        events.Select(e => e.Type).Should().Equal(JobEventType.Started, JobEventType.Failed);
        events[1].ErrorMessage.Should().Be("Pre-hook 'stop-stack' failed with exit code 3. Output: the stack is busy");
        File.Exists(BackupCalls).Should().BeFalse("no backup after a failed pre-hook");
        secrets.Calls.Should().BeEmpty("the secrets are not even asked for");
        var variables = await PostHookVariablesAsync();
        variables[HookRunner.RunStatusVariable].Should().Be("failed");
        variables[HookRunner.JobIdVariable].Should().Be(JobId.ToString("D"));
        variables[HookRunner.RunIdVariable].Should().Be(runId.ToString("D"));
        _history.Get(JobId).Should().BeNull("a failed run is no success");
    }

    [Fact]
    public async Task AFailedPreHook_OnlyWarns_WhenTheJobContinuesOnThatFailure()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        TracedRestic();
        Hook("stop-stack", "exit 1");

        await StartAsync(job: JobWithHooks("stop-stack", continueOnFailure: true));
        var events = await FinishedRunAsync();

        events.Select(e => e.Type).Should().Equal(JobEventType.Started, JobEventType.Succeeded);
        events[1].ErrorMessage.Should().Be("Pre-hook 'stop-stack' failed with exit code 1.");
        File.Exists(BackupCalls).Should().BeTrue();
    }

    [Fact]
    public async Task APreHook_ThatRunsTooLong_IsKilled_AndFailsTheRun()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        TracedRestic();
        Hook("slow", "/bin/sleep 30", timeoutSeconds: 1);

        var watch = Stopwatch.StartNew();
        await StartAsync(job: JobWithHooks("slow"));
        var events = await FinishedRunAsync();

        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
        events.Select(e => e.Type).Should().Equal(JobEventType.Started, JobEventType.Failed);
        events[1].ErrorMessage.Should().Be("Pre-hook 'slow' did not finish within 1 s.");
        File.Exists(BackupCalls).Should().BeFalse();
    }

    [Theory]
    [InlineData("missing", "Pre-hook 'missing' is not declared in agent.json on this machine.")]
    [InlineData("../../bin/sh", "Pre-hook (invalid name) is not declared in agent.json on this machine.")]
    public async Task APreHook_NotDeclaredLocally_FailsTheRun_AndTheServerCannotNameACommand(string name, string expected)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        TracedRestic();

        await StartAsync(job: JobWithHooks(name));
        var events = await FinishedRunAsync();

        events.Select(e => e.Type).Should().Equal(JobEventType.Started, JobEventType.Failed);
        events[1].ErrorMessage.Should().Be(expected);
        File.Exists(BackupCalls).Should().BeFalse();
    }

    [Fact]
    public async Task APostHook_RunsAfterASuccess_WithAClosedEnvironment_AndItsFailureOnlyWarns()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        TracedRestic();
        RecordingPostHook(exitCode: 2);

        await StartAsync(job: JobWithHooks(postHook: "restart-stack"));
        var events = await FinishedRunAsync();

        events.Select(e => e.Type).Should().Equal(JobEventType.Started, JobEventType.Succeeded);
        events[1].ErrorMessage.Should().Be("Post-hook 'restart-stack' failed with exit code 2.");
        _history.Get(JobId)!.LastSuccess.Should().NotBeNull("the backup succeeded");
        var variables = await PostHookVariablesAsync();
        variables[HookRunner.RunStatusVariable].Should().Be("succeeded");
        variables["PATH"].Should().Be(HookRunner.UnixPath);
        // What the shell adds by itself aside, only the closed list: no secret, no variable of the service.
        variables.Keys.Except(["PWD", "OLDPWD", "SHLVL", "_"]).Should().BeSubsetOf(
            [.. DestinationTester.InheritedVariables(), "PATH", HookRunner.JobIdVariable, HookRunner.RunIdVariable, HookRunner.RunStatusVariable]);
    }

    [Fact]
    public async Task ACancelledRun_StillRunsItsPostHook_WithCancelled()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        FakeRestic(LongBackup);
        RecordingPostHook();
        var runId = await StartAsync(job: JobWithHooks(postHook: "restart-stack"));
        await EventuallyAsync(() => File.Exists(Started));

        (await Handle(CancelRun(runId.ToString("D")))).Status.Should().Be(ResponseStatus.Ok);
        var events = await FinishedRunAsync();

        events.Select(e => e.Type).Should().Equal(JobEventType.Started, JobEventType.Cancelled);
        (await PostHookVariablesAsync())[HookRunner.RunStatusVariable].Should().Be("cancelled");
    }

    [Fact]
    public async Task APrunedRun_SaysSoInItsSummary()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        FakeRestic(SucceedingBackup);
        var job = Job();
        job.Retention = new RetentionPolicy { KeepLast = 2, PruneMode = PruneMode.Weekly };

        await StartAsync(job: job);
        var first = (await FinishedRunAsync()).Last();
        _sent.Clear();
        await StartAsync(job: job);
        var second = (await FinishedRunAsync()).Last();

        first.Summary.Pruned.Should().BeTrue();
        second.Summary.Pruned.Should().BeFalse("pruned less than a week ago");
    }

    public static TheoryData<string, JobDefinition?, ResponseStatus> RefusedRequests => new()
    {
        { "no job", null, ResponseStatus.ErrorInvalid },
        { "job id not a GUID", new JobDefinition { JobId = "job-1", Enabled = true, Sources = { new JobSource { Path = new PathSource { Path = "/srv" } } } }, ResponseStatus.ErrorInvalid },
        { "disabled job", new JobDefinition { JobId = JobId.ToString("D"), Enabled = false, Sources = { new JobSource { Path = new PathSource { Path = "/srv" } } } }, ResponseStatus.ErrorDisabled },
    };

    [Theory]
    [MemberData(nameof(RefusedRequests))]
    public async Task ARefusedRunJobNow_StartsNothing(string reason, JobDefinition? job, ResponseStatus expected)
    {
        var response = await Handle(RunJobNow(job));

        response.Status.Should().Be(expected, reason);
        response.ResultCase.Should().Be(CommandResponse.ResultOneofCase.None);
        _runs.RunningRunId.Should().BeNull();
        _events.Pending.Should().BeEmpty();
        _sent.Should().BeEmpty();
    }

    [Theory]
    [InlineData("")]
    [InlineData("run-1")]
    [InlineData("0193c6a4000070008000000000000022")]
    public async Task CancelRun_WithAnInvalidId_IsInvalid(string runId)
    {
        var response = await Handle(CancelRun(runId));

        response.Status.Should().Be(ResponseStatus.ErrorInvalid);
    }

    private Task<CommandResponse?> HandleRestore(RestoreDatabase restore, IRestoreSecretsClient secrets) =>
        _dispatcher.HandleAsync(new ServerMessage { CorrelationId = "restore-1", RestoreDatabase = restore }, new NoDestinationSecrets(), new FakeJobSecrets(), secrets, Ct);

    [Fact]
    public async Task ARestore_ReportsStartedThenSucceeded_WithTheRestoreTrigger_AndItsFigures()
    {
        var restoreId = Guid.CreateVersion7();

        _runs.TryStartRestore(restoreId, JobId, _ => Task.FromResult(new DatabaseRestoreOutcome(true, null, 4096, TimeSpan.FromSeconds(2)))).Should().BeTrue();
        var events = await FinishedRunAsync();

        events.Select(e => e.Type).Should().Equal(JobEventType.Started, JobEventType.Succeeded);
        events.Should().AllSatisfy(e =>
        {
            e.RunId.Should().Be(restoreId.ToString("D"));
            e.JobId.Should().Be(JobId.ToString("D"));
            e.Trigger.Should().Be(RunTrigger.DatabaseRestore);
        });
        events[1].Summary.TotalBytesProcessed.Should().Be(4096);
        events[1].Summary.DurationMs.Should().Be(2000);
        _history.Get(JobId).Should().BeNull("a restore leaves no trace in the job's local history");
    }

    [Fact]
    public async Task ARestore_TakesTheRunSlot_AndCancelRun_StopsIt()
    {
        var restoreId = Guid.CreateVersion7();
        var started = new TaskCompletionSource();

        _runs.TryStartRestore(restoreId, JobId, async ct =>
        {
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new DatabaseRestoreOutcome(true, null, 0, TimeSpan.Zero);
        }).Should().BeTrue();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        _runs.RunningRunId.Should().Be(restoreId);
        (await Handle(RunJobNow(Job()))).Status.Should().Be(ResponseStatus.ErrorBusy);
        _runs.TryStartRestore(Guid.CreateVersion7(), JobId, _ => Task.FromResult(new DatabaseRestoreOutcome(true, null, 0, TimeSpan.Zero))).Should().BeFalse();
        var busy = await HandleRestore(RestoreCommandsTests.Message(), new DatabaseRestorerTests.FakeRestoreSecrets(null));
        busy!.Status.Should().Be(ResponseStatus.ErrorBusy);

        (await Handle(CancelRun(restoreId.ToString("D")))).Status.Should().Be(ResponseStatus.Ok);
        (await FinishedRunAsync()).Last().Type.Should().Be(JobEventType.Cancelled);
    }

    [Fact]
    public async Task TryCancelBackup_StopsTheBackupInProgress_AndLeavesARestoreAlone()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        _runs.TryCancelBackup().Should().BeNull("nothing runs");

        var restoreId = Guid.CreateVersion7();
        var restoring = new TaskCompletionSource();
        _runs.TryStartRestore(restoreId, JobId, async ct =>
        {
            restoring.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new DatabaseRestoreOutcome(true, null, 0, TimeSpan.Zero);
        }).Should().BeTrue();
        await restoring.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        _runs.TryCancelBackup().Should().BeNull("a restore holds the slot but is not a backup");
        _runs.RunningRunId.Should().Be(restoreId);
        _runs.TryCancel(restoreId).Should().BeTrue();
        await _runs.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(10), Ct);

        FakeRestic(LongBackup);
        var runId = await StartAsync();
        await EventuallyAsync(() => File.Exists(Started));

        _runs.TryCancelBackup().Should().Be(runId);
        await _runs.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(20), Ct);
        await EventuallyAsync(() => _sent.Count(e => e.Type == JobEventType.Cancelled) == 2);

        _sent.Where(e => e.RunId == runId.ToString("D")).Select(e => e.Type).Should().Equal(JobEventType.Started, JobEventType.Cancelled);
        File.Exists(Interrupted).Should().BeTrue("restic was interrupted like any cancelled run");
    }

    [Fact]
    public async Task ACrashingRestore_EndsFailed_WithoutDetails()
    {
        _runs.TryStartRestore(Guid.CreateVersion7(), JobId, _ => throw new InvalidOperationException("secret detail")).Should().BeTrue();

        var final = (await FinishedRunAsync()).Last();

        final.Type.Should().Be(JobEventType.Failed);
        final.ErrorMessage.Should().Be("The restore failed on the agent.");
    }

    [Fact]
    public async Task RestoreDatabase_IsAccepted_ThenFails_WhenTheClientIsMissing_BeforeAnySecret()
    {
        var secrets = new DatabaseRestorerTests.FakeRestoreSecrets(null);
        var message = RestoreCommandsTests.Message();

        var response = await HandleRestore(message, secrets);
        response!.Status.Should().Be(ResponseStatus.Ok, response.Message);
        response.RunAccepted.RunId.Should().Be(message.RestoreId);
        var final = (await FinishedRunAsync()).Last();

        final.Type.Should().Be(JobEventType.Failed);
        final.Trigger.Should().Be(RunTrigger.DatabaseRestore);
        secrets.Calls.Should().Be(0);
    }

    [Fact]
    public async Task AnInvalidRestoreDatabase_IsAnsweredInvalid()
    {
        var message = RestoreCommandsTests.Message(target: "x`; DROP DATABASE shop");

        var response = await HandleRestore(message, new DatabaseRestorerTests.FakeRestoreSecrets(null));

        response!.Status.Should().Be(ResponseStatus.ErrorInvalid);
        _runs.RunningRunId.Should().BeNull();
    }

    private Task<CommandResponse?> HandleFileRestore(RestoreFiles restore, IRestoreSecretsClient secrets) =>
        _dispatcher.HandleAsync(new ServerMessage { CorrelationId = "restore-files-1", RestoreFiles = restore }, new NoDestinationSecrets(), new FakeJobSecrets(), secrets, Ct);

    [Fact]
    public async Task AFileRestore_NamesItsFolder_OnEveryEvent_WithTheFileRestoreTrigger()
    {
        var restoreId = Guid.CreateVersion7();
        var folder = Path.Combine(_directory, "restore", "20261211-100000-01234567");

        _runs.TryStartFileRestore(restoreId, JobId, folder, _ => Task.FromResult(new FileRestoreOutcome(true, null, 12, 4096, TimeSpan.FromSeconds(3)))).Should().BeTrue();
        var events = await FinishedRunAsync();

        events.Select(e => e.Type).Should().Equal(JobEventType.Started, JobEventType.Succeeded);
        events.Should().AllSatisfy(e =>
        {
            e.RunId.Should().Be(restoreId.ToString("D"));
            e.Trigger.Should().Be(RunTrigger.FileRestore);
            e.RestoreDirectory.Should().Be(folder);
        });
        events[1].Summary.TotalFilesProcessed.Should().Be(12);
        events[1].Summary.TotalBytesProcessed.Should().Be(4096);
        events[1].Summary.DurationMs.Should().Be(3000);
        _history.Get(JobId).Should().BeNull();
    }

    [Fact]
    public async Task RestoreFiles_WithoutRestoreDirectory_IsDisabled()
    {
        var secrets = new DatabaseRestorerTests.FakeRestoreSecrets(null);

        var response = await HandleFileRestore(FileRestoreCommandsTests.Message(), secrets);

        response!.Status.Should().Be(ResponseStatus.ErrorDisabled);
        response.Message.Should().Contain("restoreDirectory");
        _runs.RunningRunId.Should().BeNull();
        secrets.Calls.Should().Be(0);
    }

    [Fact]
    public async Task AnInvalidRestoreFiles_IsAnsweredInvalid()
    {
        _options.RestoreDirectory = Path.Combine(_directory, "restore");

        var response = await HandleFileRestore(FileRestoreCommandsTests.Message("0123abcd", "/etc/*"), new DatabaseRestorerTests.FakeRestoreSecrets(null));

        response!.Status.Should().Be(ResponseStatus.ErrorInvalid);
        _runs.RunningRunId.Should().BeNull();
    }

    [Fact]
    public async Task RestoreFiles_IsAccepted_UnderItsRestoreId_ThenFails_WithoutRestic_BeforeAnySecret()
    {
        _options.RestoreDirectory = Path.Combine(_directory, "restore");
        var secrets = new DatabaseRestorerTests.FakeRestoreSecrets(null);
        var message = FileRestoreCommandsTests.Message();

        var response = await HandleFileRestore(message, secrets);
        response!.Status.Should().Be(ResponseStatus.Ok, response.Message);
        response.RunAccepted.RunId.Should().Be(message.RestoreId);
        var events = await FinishedRunAsync();

        events.Last().Type.Should().Be(JobEventType.Failed);
        events.Should().AllSatisfy(e =>
        {
            e.Trigger.Should().Be(RunTrigger.FileRestore);
            Path.GetDirectoryName(e.RestoreDirectory).Should().Be(_options.RestoreDirectory);
        });
        secrets.Calls.Should().Be(0);
    }

    [Fact]
    public async Task AFileRestore_TakesTheRunSlot_AndCancelRun_StopsIt()
    {
        _options.RestoreDirectory = Path.Combine(_directory, "restore");
        var restoreId = Guid.CreateVersion7();
        var started = new TaskCompletionSource();
        _runs.TryStartFileRestore(restoreId, JobId, Path.Combine(_options.RestoreDirectory, "x"), async ct =>
        {
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new FileRestoreOutcome(true, null, 0, 0, TimeSpan.Zero);
        }).Should().BeTrue();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        (await HandleFileRestore(FileRestoreCommandsTests.Message(), new DatabaseRestorerTests.FakeRestoreSecrets(null)))!.Status.Should().Be(ResponseStatus.ErrorBusy);
        (await Handle(RunJobNow(Job()))).Status.Should().Be(ResponseStatus.ErrorBusy);

        (await Handle(CancelRun(restoreId.ToString("D")))).Status.Should().Be(ResponseStatus.Ok);
        var final = (await FinishedRunAsync()).Last();
        final.Type.Should().Be(JobEventType.Cancelled);
        final.RestoreDirectory.Should().EndWith("x");
    }

    private Task<CommandResponse?> HandleMaintenance(ServerMessage message, FakeJobSecrets? secrets = null)
    {
        message.CorrelationId = "maintenance-1";
        return _dispatcher.HandleAsync(message, new NoDestinationSecrets(), secrets ?? new FakeJobSecrets(), null, Ct);
    }

    /// <summary>07b: each maintenance command is accepted under its own id, takes the run slot and ends with its trigger.</summary>
    [Theory]
    [InlineData("check")]
    [InlineData("verify")]
    [InlineData("forget")]
    public async Task AMaintenanceCommand_IsAccepted_UnderItsId_ThenFails_WithoutRestic_BeforeAnySecret(string kind)
    {
        var id = Guid.CreateVersion7().ToString("D");
        var (message, trigger) = kind switch
        {
            "check" => (new ServerMessage { CheckRepository = new CheckRepository { CheckId = id, JobId = JobId.ToString("D"), ReadDataPercent = 5 } }, RunTrigger.IntegrityCheck),
            "verify" => (new ServerMessage { VerifyRestore = new VerifyRestore { TestId = id, JobId = JobId.ToString("D"), SampleSize = 10 } }, RunTrigger.RestoreTest),
            _ => (new ServerMessage { ForgetSnapshots = new ForgetSnapshots { DeletionId = id, JobId = JobId.ToString("D"), SnapshotIds = { new string('a', 64) }, MinimumAgeDays = 7 } }, RunTrigger.SnapshotDeletion),
        };
        var secrets = new FakeJobSecrets();

        var response = await HandleMaintenance(message, secrets);
        response!.Status.Should().Be(ResponseStatus.Ok, response.Message);
        response.RunAccepted.RunId.Should().Be(id);
        var events = await FinishedRunAsync();

        events.Select(e => e.Type).Should().Equal(JobEventType.Started, JobEventType.Failed);
        events.Should().AllSatisfy(e =>
        {
            e.RunId.Should().Be(id);
            e.Trigger.Should().Be(trigger);
        });
        events[1].ErrorMessage.Should().Contain("restic");
        secrets.Calls.Should().BeEmpty();
        _history.Get(JobId).Should().BeNull("an operation is not a backup: no catch-up, no prune date");
    }

    [Fact]
    public async Task AnInvalidMaintenanceCommand_IsAnsweredInvalid()
    {
        var response = await HandleMaintenance(new ServerMessage { CheckRepository = new CheckRepository { CheckId = Guid.NewGuid().ToString("D"), JobId = JobId.ToString("D"), ReadDataPercent = 101 } });

        response!.Status.Should().Be(ResponseStatus.ErrorInvalid);
        _runs.RunningRunId.Should().BeNull();
    }

    [Fact]
    public async Task AMaintenanceCommand_WhileARunIsInProgress_IsBusy_AndAnIntegrityResultTravelsOnTheFinalEvent()
    {
        var checkId = Guid.CreateVersion7();
        var release = new TaskCompletionSource();
        _runs.TryStartMaintenance(checkId, JobId, RunTrigger.IntegrityCheck, async ct =>
        {
            await release.Task.WaitAsync(ct);
            var outcome = new BackupHub.Agent.Maintenance.MaintenanceOutcome(true, null, TimeSpan.FromSeconds(2))
            {
                Integrity = new IntegrityResult { Damaged = true, ErrorCount = 1, ReadDataPercent = 5 },
            };
            return at => JobEvents.MaintenanceFinished(checkId, JobId, RunTrigger.IntegrityCheck, at, outcome, e => e.Integrity = outcome.Integrity);
        }).Should().BeTrue();

        var busy = await HandleMaintenance(new ServerMessage { VerifyRestore = new VerifyRestore { TestId = Guid.NewGuid().ToString("D"), JobId = JobId.ToString("D"), SampleSize = 1 } });
        busy!.Status.Should().Be(ResponseStatus.ErrorBusy);
        release.SetResult();
        var final = (await FinishedRunAsync()).Last();

        final.Type.Should().Be(JobEventType.Succeeded);
        final.Integrity.Damaged.Should().BeTrue();
        final.Summary.DurationMs.Should().Be(2000);
    }

    private sealed class FakeJobSecrets(RpcException? error = null) : IJobSecretsClient
    {
        public ConcurrentQueue<(Guid JobId, Guid RunId)> Calls { get; } = new();

        public Task<GetJobSecretsResponse> GetAsync(Guid jobId, Guid runId, CancellationToken cancellationToken)
        {
            Calls.Enqueue((jobId, runId));
            return error is null ? Task.FromResult(JobSecretsTests.Valid()) : Task.FromException<GetJobSecretsResponse>(error);
        }
    }

    private sealed class NoDestinationSecrets : IDestinationSecretsClient
    {
        public Task<GetDestinationSecretsResponse> GetAsync(string destinationId, string correlationId, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Not used by runs.");
    }
}
