using BackupHub.Agent.Browsing;
using BackupHub.Agent.Configuration;
using BackupHub.Agent.Jobs;
using BackupHub.Agent.Tests.Destinations;
using BackupHub.Agent.Tools;
using BackupHub.Contracts.V1;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BackupHub.Agent.Tests.Jobs;

/// <summary>
/// Phase 04, sub-step 04c-1: the restic executor with a fake restic. Sources checked by the agent with links resolved
/// before any secret is fetched; <c>snapshots</c> -> <c>init</c> if missing -> <c>backup --json</c>; secrets in
/// restic's environment only; errors masked.
/// </summary>
public sealed class BackupExecutorTests : IDisposable
{
    private static readonly Guid JobId = Guid.Parse("0193c6a4-0000-7000-8000-000000000011");
    private static readonly Guid RunId = Guid.Parse("0193c6a4-0000-7000-8000-000000000022");

    private readonly string _directory = Directory.CreateTempSubdirectory("bh-job-").FullName;
    private readonly ListLogger<BackupExecutor> _logs = new();

    public BackupExecutorTests()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(Path.Combine(Root, "docs"));
        File.WriteAllText(Path.Combine(Root, "notes.txt"), "x");
        Directory.CreateDirectory(Outside);
        FakeTool.Script(_directory, "rclone", "exit 0");
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Root => Path.Combine(_directory, "root");

    private string Outside => Path.Combine(_directory, "outside");

    private string DataDirectory => Path.Combine(_directory, "data");

    private string CallsFile => Path.Combine(_directory, "calls");

    private string EnvFile => Path.Combine(_directory, "env");

    private string RepositoryState => Path.Combine(_directory, "repository-exists");

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    /// <summary>
    /// A fake restic: records each call (a line <c>=== command</c>, then one argument per line), keeps the repository
    /// state in a file, and runs <paramref name="backup"/> for <c>backup</c> (after recording its environment).
    /// </summary>
    private void FakeRestic(string? backup = null, string snapshots = "", string forget = "exit 0") =>
        FakeTool.Script(_directory, "restic", $$"""
            cmd=""
            for a in "$@"; do case "$a" in snapshots|init|backup|forget) cmd="$a"; break;; esac; done
            printf '%s\n' "=== $cmd" "$@" >> '{{CallsFile}}'
            case "$cmd" in
              snapshots)
                {{snapshots}}
                [ -f '{{RepositoryState}}' ] && exit 0
                echo "Fatal: repository does not exist: unable to open config file" >&2
                exit 10;;
              init)
                : > '{{RepositoryState}}'
                exit 0;;
              backup)
                export -p > '{{EnvFile}}'
                {{backup ?? DefaultBackup}};;
              forget)
                {{forget}};;
            esac
            exit 1
            """);

    private static string DefaultBackup => $"""
        echo '{ResticOutputTests.StatusLine}'
        echo 'some text restic prints'
        echo '{ResticOutputTests.SummaryLine}'
        exit 0
        """;

    private ToolVersionDetector Tools() => new(
        Options.Create(new AgentOptions { ResticPath = Path.Combine(_directory, "restic"), RclonePath = Path.Combine(_directory, "rclone") }),
        NullLogger<ToolVersionDetector>.Instance);

    private BackupExecutor Executor(string? dataDirectory = null, ToolVersionDetector? tools = null)
    {
        var data = dataDirectory ?? DataDirectory;
        var options = Options.Create(new AgentOptions
        {
            DataDirectory = data,
            ResticPath = Path.Combine(_directory, "restic"),
            RclonePath = Path.Combine(_directory, "rclone"),
        });
        var guard = new PathGuard([Root], BrowsingExclusions.Default(data));
        return new BackupExecutor(options, tools ?? new ToolVersionDetector(options, NullLogger<ToolVersionDetector>.Instance), guard, _logs);
    }

    private BackupRequest Request(IReadOnlyList<string>? sources = null, IReadOnlyList<string>? excludes = null, RetentionPlan? retention = null, int? uploadLimit = null) =>
        new(JobId, RunId, sources ?? [Path.Combine(Root, "docs"), Path.Combine(Root, "notes.txt")], excludes ?? ["*.tmp"], uploadLimit, retention);

    private async Task<List<string[]>> Calls()
    {
        if (!File.Exists(CallsFile))
        {
            return [];
        }

        var calls = new List<string[]>();
        foreach (var line in await File.ReadAllLinesAsync(CallsFile, Ct))
        {
            if (line.StartsWith("=== ", StringComparison.Ordinal))
            {
                calls.Add([line[4..]]);
            }
            else
            {
                calls[^1] = [.. calls[^1], line];
            }
        }

        return calls;
    }

    [Theory]
    [InlineData("0.16.4", true)]
    [InlineData("0.17.0", false)]
    [InlineData("0.18.1", false)]
    public async Task AResticOlderThan017_IsRefused_BeforeAnySecretIsAskedFor(string version, bool refused)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        FakeRestic();
        var restic = File.ReadAllText(Path.Combine(_directory, "restic"));
        FakeTool.Script(_directory, "restic", restic.Replace("#!/bin/sh\n", $"[ \"$1\" = version ] && echo 'restic {version} compiled with go1.23 on linux/amd64' && exit 0\n", StringComparison.Ordinal));
        var tools = Tools();
        (await tools.DetectAsync(AgentTool.Restic, Ct)).Should().Be(version);
        var secrets = new FakeJobSecrets();

        var outcome = await Executor(tools: tools).RunAsync(Request(), secrets, null, Ct);

        if (refused)
        {
            outcome.Succeeded.Should().BeFalse();
            outcome.Failure.Should().Be(BackupFailure.ToolTooOld);
            outcome.ErrorMessage.Should().Be($"restic {version} is too old: version 0.17.0 or later is required.");
            secrets.Calls.Should().BeEmpty();
            (await Calls()).Should().BeEmpty();
        }
        else
        {
            outcome.Succeeded.Should().BeTrue(outcome.ErrorMessage);
        }
    }

    [Fact]
    public async Task AFirstRun_InitializesTheRepository_ThenBacksUp()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        FakeRestic();
        var secrets = new FakeJobSecrets();

        var outcome = await Executor().RunAsync(Request(), secrets, null, Ct);

        outcome.Succeeded.Should().BeTrue();
        outcome.RepositoryInitialized.Should().BeTrue();
        outcome.ErrorMessage.Should().BeNull();
        outcome.Summary.Should().Be(new ResticSummary(ResticOutputTests.SnapshotId, 5, 2, 3, 4096, 10, 1000, 1.5));
        secrets.Calls.Should().Equal((JobId, RunId));

        var calls = await Calls();
        calls.Select(c => c[0]).Should().Equal("snapshots", "init", "backup");
        string[] global = ["-r", JobSecretsTests.Repository, "-o", $"rclone.program={Path.Combine(_directory, "rclone")}", "--json"];
        calls.Should().AllSatisfy(c => c[1..6].Should().Equal(global));
        calls[2][6..].Should().Equal(
            "backup", "--tag", $"bh-job:{JobId:D}", $"--exclude={DataDirectory}", "--exclude=*.tmp",
            "--", Path.Combine(Root, "docs"), Path.Combine(Root, "notes.txt"));
    }

    [Fact]
    public async Task ARetentionPolicy_ForgetsTheJobsSnapshots_AfterASuccessfulBackup_KeepingTheRecentOnes()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        FakeRestic();
        await File.WriteAllTextAsync(RepositoryState, string.Empty, Ct);

        var outcome = await Executor().RunAsync(Request(retention: new RetentionPlan(3, 7, 0, 12, 0, Prune: false), uploadLimit: 512), new FakeJobSecrets(), null, Ct);

        outcome.Succeeded.Should().BeTrue();
        outcome.Pruned.Should().BeFalse();
        outcome.ErrorMessage.Should().BeNull();
        var calls = await Calls();
        calls.Select(c => c[0]).Should().Equal("snapshots", "backup", "forget");
        calls[2][6..].Should().Equal(
            "forget", "--tag", $"bh-job:{JobId:D}", "--group-by=tags", "--keep-last=3", "--keep-daily=7", "--keep-monthly=12", "--keep-within=7d");
    }

    [Fact]
    public async Task ADuePrune_IsDoneByForget_WithTheUploadLimit()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        FakeRestic();
        await File.WriteAllTextAsync(RepositoryState, string.Empty, Ct);

        var outcome = await Executor().RunAsync(Request(retention: new RetentionPlan(1, 0, 0, 0, 0, Prune: true), uploadLimit: 512), new FakeJobSecrets(), null, Ct);

        outcome.Pruned.Should().BeTrue();
        (await Calls())[2][6..].Should().Equal(
            "forget", "--tag", $"bh-job:{JobId:D}", "--group-by=tags", "--keep-last=1", "--keep-within=7d", "--prune", "--limit-upload=512");
    }

    /// <summary>07b (F26, S15): the tenant's minimum age reaches restic; an absent value keeps the 7-day default, never below 1 day.</summary>
    [Theory]
    [InlineData(0u, "--keep-within=7d")]
    [InlineData(30u, "--keep-within=30d")]
    [InlineData(1u, "--keep-within=1d")]
    [InlineData(5000u, "--keep-within=365d")]
    public void TheMinimumAge_ComesFromThePolicy(uint days, string expected)
    {
        var plan = RetentionPlan.From(new Contracts.V1.RetentionPolicy { KeepLast = 2, KeepWithinDays = days }, prune: false)!;

        BackupExecutor.ForgetArguments(JobId, plan, null).Should().Contain(expected).And.ContainSingle(a => a.StartsWith("--keep-within", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NoRetention_OrAFailedBackup_ForgetsNothing()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        RetentionPlan.From(new RetentionPolicy(), prune: true).Should().BeNull("all 0: everything is kept");
        RetentionPlan.From(null, prune: true).Should().BeNull();
        FakeRestic(backup: "echo 'Fatal: unable to save snapshot' >&2\nexit 1");
        await File.WriteAllTextAsync(RepositoryState, string.Empty, Ct);

        var outcome = await Executor().RunAsync(Request(retention: new RetentionPlan(1, 0, 0, 0, 0, Prune: true)), new FakeJobSecrets(), null, Ct);

        outcome.Succeeded.Should().BeFalse();
        (await Calls()).Select(c => c[0]).Should().Equal("snapshots", "backup");
    }

    [Fact]
    public async Task AFailedRetention_LeavesTheRunSucceeded_WithAMaskedWarning()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        FakeRestic(forget: $"echo 'Fatal: unable to create lock with {JobSecretsTests.Password}' >&2\nexit 11");
        await File.WriteAllTextAsync(RepositoryState, string.Empty, Ct);

        var outcome = await Executor().RunAsync(Request(retention: new RetentionPlan(1, 0, 0, 0, 0, Prune: true)), new FakeJobSecrets(), null, Ct);

        outcome.Succeeded.Should().BeTrue("the snapshot exists");
        outcome.Pruned.Should().BeFalse();
        outcome.ErrorMessage.Should().StartWith("Snapshot created, but the retention failed: ").And.Contain("unable to create lock").And.NotContain(JobSecretsTests.Password);
    }

    [Fact]
    public async Task AFailedRetention_AfterAnIncompleteBackup_KeepsBothWarnings()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        FakeRestic(backup: $"echo '{ResticOutputTests.SummaryLine}'\nexit 3", forget: "exit 1");
        await File.WriteAllTextAsync(RepositoryState, string.Empty, Ct);

        var outcome = await Executor().RunAsync(Request(retention: new RetentionPlan(1, 0, 0, 0, 0, Prune: false)), new FakeJobSecrets(), null, Ct);

        outcome.Succeeded.Should().BeTrue();
        outcome.ErrorMessage.Should().Be("Snapshot created, but some files could not be read. The retention failed: restic forget failed with exit code 1.");
    }

    [Fact]
    public async Task AnExistingRepository_IsNotInitializedAgain()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        FakeRestic();
        await File.WriteAllTextAsync(RepositoryState, string.Empty, Ct);

        var outcome = await Executor().RunAsync(Request(), new FakeJobSecrets(), null, Ct);

        outcome.Succeeded.Should().BeTrue();
        outcome.RepositoryInitialized.Should().BeFalse();
        (await Calls()).Select(c => c[0]).Should().Equal("snapshots", "backup");
    }

    [Fact]
    public async Task Secrets_GoToResticsEnvironmentOnly()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        FakeRestic();

        await Executor().RunAsync(Request(), new FakeJobSecrets(), null, Ct);

        var arguments = string.Join('\n', (await Calls()).SelectMany(c => c));
        arguments.Should().NotContainAny(JobSecretsTests.Password, RcloneSecretsTests.ClientSecret, RcloneSecretsTests.AccessToken, RcloneSecretsTests.RefreshToken);
        var environment = await File.ReadAllTextAsync(EnvFile, Ct);
        FakeTool.ExportedNames(environment).Where(n => !n.StartsWith("RCLONE_CONFIG_BHGDRIVE_", StringComparison.Ordinal)).Should().BeSubsetOf(
        [
            "PWD", "TMPDIR", "TEMP", "TMP", "RESTIC_PASSWORD", "RESTIC_CACHE_DIR", "RESTIC_PROGRESS_FPS", "RCLONE_CONFIG", "RCLONE_CACHE_DIR",
            "HTTPS_PROXY", "https_proxy", "HTTP_PROXY", "http_proxy", "NO_PROXY", "no_proxy", "SSL_CERT_FILE", "SSL_CERT_DIR",
        ]);
        environment.Should().Contain($"RESTIC_PASSWORD='{JobSecretsTests.Password}'")
            .And.Contain("RCLONE_CONFIG='/dev/null'")
            .And.Contain("RESTIC_PROGRESS_FPS='1'")
            .And.NotContain("export HOME=").And.NotContain("export PATH=").And.NotContain("LD_PRELOAD");
        _logs.Messages.Should().NotContain(m => m.Contains(JobSecretsTests.Password) || m.Contains(RcloneSecretsTests.ClientSecret));
    }

    [Fact]
    public async Task EveryStatusLine_IsReported()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        FakeRestic();
        var progress = new ListProgress();

        await Executor().RunAsync(Request(), new FakeJobSecrets(), progress, Ct);

        progress.Reports.Should().Equal(new ResticStatus(0.3, 3, 10, 300, 1000, 1, 3, 7));
    }

    [Fact]
    public async Task UnreadableFiles_StillGiveASnapshot_WithAWarning()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        FakeRestic($"""
            echo '{ResticOutputTests.StatusLine}'
            echo '{ResticOutputTests.SummaryLine}'
            echo 'Warning: at least one source file could not be read' >&2
            exit 3
            """);

        var outcome = await Executor().RunAsync(Request(), new FakeJobSecrets(), null, Ct);

        outcome.Succeeded.Should().BeTrue();
        outcome.Incomplete.Should().BeTrue();
        outcome.UnreadableFiles.Should().Be(1);
        outcome.ErrorMessage.Should().Be("Snapshot created, but 1 file(s) could not be read.");
        outcome.Summary!.SnapshotId.Should().Be(ResticOutputTests.SnapshotId);
    }

    [Fact]
    public async Task AWrongPassword_StopsBeforeTheBackup()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        FakeRestic(snapshots: "echo 'Fatal: wrong password or no key found' >&2; exit 12");

        var outcome = await Executor().RunAsync(Request(), new FakeJobSecrets(), null, Ct);

        outcome.Should().BeEquivalentTo(new { Succeeded = false, Failure = BackupFailure.Repository, ErrorMessage = "Wrong repository password." });
        (await Calls()).Select(c => c[0]).Should().Equal("snapshots");
    }

    [Fact]
    public async Task ALockedRepository_IsARepositoryFailure()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        FakeRestic(snapshots: "echo 'Fatal: unable to create lock in backend: repository is already locked' >&2; exit 11");

        var outcome = await Executor().RunAsync(Request(), new FakeJobSecrets(), null, Ct);

        outcome.Failure.Should().Be(BackupFailure.Repository);
        outcome.ErrorMessage.Should().Contain("already locked");
    }

    [Fact]
    public async Task AFailedInit_IsReported_AndNothingIsBackedUp()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        FakeTool.Script(_directory, "restic", $$"""
            for a in "$@"; do case "$a" in init) echo "Fatal: create repository failed: {{RcloneSecretsTests.AccessToken}}" >&2; exit 1;; esac; done
            exit 10
            """);

        var outcome = await Executor().RunAsync(Request(), new FakeJobSecrets(), null, Ct);

        outcome.Failure.Should().Be(BackupFailure.Restic);
        outcome.ErrorMessage.Should().Be("Fatal: create repository failed: ***");
    }

    [Fact]
    public async Task AFailedBackup_GivesItsLastErrorLine_Masked()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        FakeRestic($"""
            echo "rclone: couldn't fetch token for {RcloneSecretsTests.RefreshToken}" >&2
            echo "Fatal: unable to save snapshot: password {JobSecretsTests.Password} refused, token {RcloneSecretsTests.AccessToken}" >&2
            exit 1
            """);

        var outcome = await Executor().RunAsync(Request(), new FakeJobSecrets(), null, Ct);

        outcome.Failure.Should().Be(BackupFailure.Restic);
        outcome.ErrorMessage.Should().Be("Fatal: unable to save snapshot: password *** refused, token ***");
    }

    [Fact]
    public async Task ABackupWithoutSummary_IsAFailure()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        FakeRestic("exit 0");

        var outcome = await Executor().RunAsync(Request(), new FakeJobSecrets(), null, Ct);

        outcome.Succeeded.Should().BeFalse();
        outcome.Failure.Should().Be(BackupFailure.Restic);
    }

    [Fact]
    public async Task ExclusionsStartingWithADash_StayValues()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        FakeRestic();

        await Executor().RunAsync(Request(excludes: ["--password-command=/bin/sh", "-x"]), new FakeJobSecrets(), null, Ct);

        (await Calls())[^1].Should().Contain(["--exclude=--password-command=/bin/sh", "--exclude=-x"]).And.NotContain("--password-command=/bin/sh");
    }

    [Fact]
    public void TheUploadLimit_IsPassedToTheBackupOnly_BeforeTheSources()
    {
        var limited = BackupExecutor.BackupArguments(Request() with { UploadLimitKiBPerSecond = 2048 }, DataDirectory);

        limited.Should().Contain("--limit-upload=2048");
        limited.IndexOf("--limit-upload=2048").Should().BeLessThan(limited.IndexOf("--"));

        BackupExecutor.BackupArguments(Request(), DataDirectory).Should().NotContain(a => a.StartsWith("--limit-upload", StringComparison.Ordinal));
        BackupExecutor.BackupArguments(Request() with { UploadLimitKiBPerSecond = 0 }, DataDirectory)
            .Should().NotContain(a => a.StartsWith("--limit-upload", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheUploadLimit_ReachesTheBackupCommand_AndNotTheOtherResticCommands()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        FakeRestic();

        await Executor().RunAsync(Request() with { UploadLimitKiBPerSecond = 512 }, new FakeJobSecrets(), null, Ct);

        var calls = await Calls();
        calls.Where(c => c[0].Contains("backup", StringComparison.Ordinal) || c.Contains("backup")).Should().NotBeEmpty();
        calls.Where(c => c.Contains("--limit-upload=512")).Should().ContainSingle().Which.Should().Contain("backup");
    }

    [Fact]
    public void UnderWindows_TheBackupReadsAVolumeSnapshot()
    {
        var arguments = BackupExecutor.BackupArguments(Request(), DataDirectory);

        arguments.Contains("--use-fs-snapshot").Should().Be(OperatingSystem.IsWindows());
        arguments.IndexOf("--").Should().Be(arguments.Count - 3);
    }

    [Theory]
    [InlineData("outside")]
    [InlineData("link-out")]
    [InlineData("missing")]
    [InlineData("dotdot")]
    [InlineData("relative")]
    [InlineData("root-prefix")]
    public async Task ASourceTheAgentRefuses_StopsTheRun_BeforeAnySecretIsFetched(string kind)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix paths and symbolic links.");
        FakeRestic();
        File.CreateSymbolicLink(Path.Combine(Root, "link-out"), Outside);
        Directory.CreateDirectory(Root + "2");
        var source = kind switch
        {
            "outside" => Outside,
            "link-out" => Path.Combine(Root, "link-out"),
            "missing" => Path.Combine(Root, "missing"),
            "dotdot" => Path.Combine(Root, "docs") + "/../../outside",
            "relative" => "root/docs",
            _ => Root + "2",
        };
        var secrets = new FakeJobSecrets();

        var outcome = await Executor().RunAsync(Request([Path.Combine(Root, "docs"), source]), secrets, null, Ct);

        outcome.Failure.Should().Be(BackupFailure.SourceRefused);
        outcome.ErrorMessage.Should().StartWith($"Source refused by the agent: {source} (");
        secrets.Calls.Should().BeEmpty();
        (await Calls()).Should().BeEmpty();
    }

    [Fact]
    public async Task ALinkStayingInsideTheRoots_IsAccepted()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix paths and symbolic links.");
        FakeRestic();
        File.CreateSymbolicLink(Path.Combine(Root, "link-in"), Path.Combine(Root, "docs"));

        var outcome = await Executor().RunAsync(Request([Path.Combine(Root, "link-in")]), new FakeJobSecrets(), null, Ct);

        outcome.Succeeded.Should().BeTrue();
    }

    [Fact]
    public async Task TheAgentDataDirectory_CannotBeASource()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix paths.");
        FakeRestic();
        var data = Path.Combine(Root, "agent-data");
        Directory.CreateDirectory(data);
        var secrets = new FakeJobSecrets();

        var outcome = await Executor(data).RunAsync(Request([data]), secrets, null, Ct);

        outcome.Failure.Should().Be(BackupFailure.SourceRefused);
        secrets.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task AMalformedRequest_IsRefused()
    {
        var secrets = new FakeJobSecrets();
        var executor = Executor();

        (await executor.RunAsync(Request(sources: []), secrets, null, Ct)).Failure.Should().Be(BackupFailure.InvalidRequest);
        (await executor.RunAsync(Request(sources: [.. Enumerable.Repeat(Root, BackupExecutor.MaxSources + 1)]), secrets, null, Ct))
            .Failure.Should().Be(BackupFailure.InvalidRequest);
        (await executor.RunAsync(Request(excludes: ["a\nb"]), secrets, null, Ct)).Failure.Should().Be(BackupFailure.InvalidRequest);
        (await executor.RunAsync(Request(excludes: [string.Empty]), secrets, null, Ct)).Failure.Should().Be(BackupFailure.InvalidRequest);
        secrets.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task MissingTools_StopTheRun_BeforeAnySecretIsFetched()
    {
        var secrets = new FakeJobSecrets();

        var outcome = await Executor().RunAsync(Request(), secrets, null, Ct);

        outcome.Failure.Should().Be(BackupFailure.ToolMissing);
        secrets.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task RefusedOrUnfitSecrets_StopTheRun()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        FakeRestic();
        var unfit = JobSecretsTests.Valid();
        unfit.RcloneEnv["LD_PRELOAD"] = "/tmp/evil.so";

        var refused = await Executor().RunAsync(Request(), new FakeJobSecrets(error: new RpcException(new Status(StatusCode.PermissionDenied, "no"))), null, Ct);
        var rejected = await Executor().RunAsync(Request(), new FakeJobSecrets(unfit), null, Ct);

        refused.Should().BeEquivalentTo(new { Failure = BackupFailure.SecretsRefused, ErrorMessage = "The server did not hand over the job secrets (PermissionDenied)." });
        rejected.Failure.Should().Be(BackupFailure.SecretsRefused);
        (await Calls()).Should().BeEmpty();
    }

    [Fact]
    public async Task Cancellation_StopsRestic()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        var started = Path.Combine(_directory, "started");
        FakeRestic($"""
            : > '{started}'
            echo '{ResticOutputTests.StatusLine}'
            exec /bin/sleep 30
            """);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var progress = new ListProgress(_ => cancel.Cancel());
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var run = () => Executor().RunAsync(Request(), new FakeJobSecrets(), progress, cancel.Token);

        await run.Should().ThrowAsync<OperationCanceledException>();
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(15));
        File.Exists(started).Should().BeTrue();
    }

    private sealed class FakeJobSecrets(GetJobSecretsResponse? response = null, RpcException? error = null) : IJobSecretsClient
    {
        public List<(Guid JobId, Guid RunId)> Calls { get; } = [];

        public Task<GetJobSecretsResponse> GetAsync(Guid jobId, Guid runId, CancellationToken cancellationToken)
        {
            Calls.Add((jobId, runId));
            return error is null ? Task.FromResult(response ?? JobSecretsTests.Valid()) : Task.FromException<GetJobSecretsResponse>(error);
        }
    }

    /// <summary>Synchronous, unlike <see cref="Progress{T}"/>: every report is there when the run returns.</summary>
    private sealed class ListProgress(Action<ResticStatus>? onReport = null) : IProgress<ResticStatus>
    {
        private readonly List<ResticStatus> _reports = [];

        public IReadOnlyList<ResticStatus> Reports
        {
            get
            {
                lock (_reports)
                {
                    return [.. _reports];
                }
            }
        }

        public void Report(ResticStatus value)
        {
            lock (_reports)
            {
                _reports.Add(value);
            }

            onReport?.Invoke(value);
        }
    }
}
