using BackupHub.Agent.Browsing;
using BackupHub.Agent.Configuration;
using BackupHub.Agent.Jobs;
using BackupHub.Agent.Maintenance;
using BackupHub.Agent.Processes;
using BackupHub.Agent.Tests.Jobs;
using BackupHub.Agent.Tools;
using BackupHub.Contracts.V1;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BackupHub.Agent.Tests.Maintenance;

/// <summary>
/// Sub-step 07b: the integrity check finds a corrupted repository (F20), the restore test restores, compares and leaves
/// no temporary file (F23), the deletion refuses a young or foreign snapshot (F26). A real restic (CI Linux) gives the
/// acceptance criteria; a fake restic checks the arguments and the failures.
/// </summary>
public sealed class MaintenanceRunnerTests : IDisposable
{
    private static readonly Guid JobId = MaintenanceCommandsTests.JobId;
    private static readonly Guid OperationId = Guid.Parse("0193c6a4-0000-7000-8000-0000000000c2");

    private readonly string _directory = Directory.CreateTempSubdirectory("bh-maintenance-").FullName;

    public MaintenanceRunnerTests()
    {
        FakeTool.Script(_directory, "rclone", "exit 0");
        Directory.CreateDirectory(Source);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string DataDirectory => Path.Combine(_directory, "data");

    private string Repository => Path.Combine(_directory, "repository");

    private string Source => Path.Combine(_directory, "source");

    private string CallsFile => Path.Combine(_directory, "calls");

    private static string? ResticPath =>
        new[] { Environment.GetEnvironmentVariable("BACKUPHUB_TEST_RESTIC"), "/usr/local/bin/restic", "/usr/bin/restic" }
            .FirstOrDefault(p => !string.IsNullOrEmpty(p) && File.Exists(p));

    public void Dispose()
    {
        TemporaryTree.TryDelete(_directory);
    }

    private MaintenanceRunner Runner(string? restic = null, TimeProvider? time = null)
    {
        var options = Options.Create(new AgentOptions
        {
            DataDirectory = DataDirectory,
            ResticPath = restic ?? Path.Combine(_directory, "restic"),
            RclonePath = Path.Combine(_directory, "rclone"),
        });
        return new MaintenanceRunner(
            options,
            new ToolVersionDetector(options, NullLogger<ToolVersionDetector>.Instance),
            new PathGuard([Source], BrowsingExclusions.Default(DataDirectory)),
            time ?? TimeProvider.System,
            NullLogger<MaintenanceRunner>.Instance)
        {
            StopGracePeriod = TimeSpan.FromSeconds(1),
            Random = new Random(7),
        };
    }

    /// <summary>A restic that strips the remote arguments and works on the local test repository.</summary>
    private MaintenanceRunner RealRunner(TimeProvider? time = null) =>
        Runner(FakeTool.Script(_directory, "restic-local", $"shift 4\nexec '{ResticPath}' -r '{Repository}' \"$@\""), time);

    private static void SkipUnlessReal()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "A Linux restic with a local repository.");
        Assert.SkipWhen(ResticPath is null, "restic is not installed (BACKUPHUB_TEST_RESTIC).");
    }

    private async Task<string> ResticAsync(params string[] arguments)
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["RESTIC_PASSWORD"] = JobSecretsTests.Password,
            ["RESTIC_CACHE_DIR"] = Path.Combine(_directory, "cache"),
        };
        var result = await ChildProcessRunner.RunAsync(new ChildProcessStart(ResticPath!, ["-r", Repository, .. arguments], environment, TimeSpan.FromMinutes(2)), Ct);
        result.ExitCode.Should().Be(0, result.StandardError);
        return result.StandardOutput;
    }

    private async Task<List<string>> SnapshotIdsAsync() =>
        [.. BackupHub.Agent.Snapshots.SnapshotCommands.ParseSnapshots(await ResticAsync("snapshots", "--json"), null)!.Snapshots.Select(s => s.Id)];

    private async Task BackUpSourceAsync(string? tag = null)
    {
        await ResticAsync("backup", "--tag", tag ?? $"bh-job:{JobId}", "--", Source);
    }

    private static IntegrityCheckRequest Check(int percent = 100) => new(OperationId, JobId, percent);

    private static RestoreTestRequest Test(int size = 10) => new(OperationId, JobId, size);

    private static SnapshotDeletionRequest Deletion(int days, params string[] ids) => new(OperationId, JobId, ids, days);

    private string VerifyRoot => Path.Combine(DataDirectory, MaintenanceRunner.VerifyFolderName);

    private void AssertNoTemporaryFile() =>
        (Directory.Exists(VerifyRoot) ? Directory.EnumerateFileSystemEntries(VerifyRoot) : []).Should().BeEmpty("the test deletes its folder");

    /// <summary>Acceptance criterion « un dépôt volontairement corrompu est détecté par CheckRepository ».</summary>
    [Fact]
    public async Task ARealRepository_IsHealthy_ThenACorruptedPack_IsDetected()
    {
        SkipUnlessReal();
        var random = new byte[2_000_000];
        Random.Shared.NextBytes(random);
        await File.WriteAllBytesAsync(Path.Combine(Source, "data.bin"), random, Ct);
        await ResticAsync("init");
        await BackUpSourceAsync();
        var runner = RealRunner();
        var secrets = new FakeJobSecrets();

        var healthy = await runner.CheckAsync(Check(), secrets, Ct);
        healthy.Succeeded.Should().BeTrue(healthy.Message);
        healthy.Integrity!.Damaged.Should().BeFalse();
        healthy.Integrity.ReadDataPercent.Should().Be(100);
        secrets.Calls.Should().ContainSingle().Which.Should().Be((JobId, OperationId), "the check's id stands for the run in the server's audit");

        var pack = Directory.EnumerateFiles(Path.Combine(Repository, "data"), "*", SearchOption.AllDirectories).OrderByDescending(f => new FileInfo(f).Length).First();
        if (!OperatingSystem.IsWindows())
        {
            // restic writes its packs read-only (0400): only root could write them as they are.
            File.SetUnixFileMode(pack, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        await using (var stream = new FileStream(pack, FileMode.Open, FileAccess.Write))
        {
            stream.Seek(200, SeekOrigin.Begin);
            await stream.WriteAsync("XXXXXXXXXXXXXXXX"u8.ToArray(), Ct);
        }

        var damaged = await runner.CheckAsync(Check(), secrets, Ct);
        damaged.Succeeded.Should().BeTrue("the check ran; it found errors");
        damaged.Integrity!.Damaged.Should().BeTrue();
        damaged.Integrity.ErrorCount.Should().BeGreaterThan(0);
        damaged.Integrity.BrokenPacks.Should().ContainSingle().Which.Should().Be(Path.GetFileName(pack));
        damaged.Integrity.Errors.Should().NotBeEmpty().And.OnlyContain(e => !e.Contains(JobSecretsTests.Password, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AMissingRepository_FailsTheCheck_WithoutAResult()
    {
        SkipUnlessReal();

        var outcome = await RealRunner().CheckAsync(Check(0), new FakeJobSecrets(), Ct);

        outcome.Succeeded.Should().BeFalse();
        outcome.Integrity.Should().BeNull();
        outcome.Message.Should().Contain("does not exist");
    }

    /// <summary>Acceptance criterion « un test de restauration automatique produit un rapport et ne laisse aucun fichier temporaire ».</summary>
    [Fact]
    public async Task ARealRestoreTest_ComparesWithTheSources_AndLeavesNothing()
    {
        SkipUnlessReal();
        Directory.CreateDirectory(Path.Combine(Source, "deep", "er"));
        await File.WriteAllTextAsync(Path.Combine(Source, "same.txt"), "unchanged", Ct);
        await File.WriteAllTextAsync(Path.Combine(Source, "changed.txt"), "before", Ct);
        await File.WriteAllTextAsync(Path.Combine(Source, "tampered.txt"), "original", Ct);
        await File.WriteAllTextAsync(Path.Combine(Source, "deep", "er", "readonly.txt"), "kept", Ct);
        if (!OperatingSystem.IsWindows())
        {
            // Restored without write right: the test folder must still go.
            File.SetUnixFileMode(Path.Combine(Source, "deep", "er"), UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }

        await ResticAsync("init");
        await BackUpSourceAsync();
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(Path.Combine(Source, "deep", "er"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        // Changed after the snapshot: other content, other time. Tampered: other content, same size and time (bit rot
        // seen from the backup's side: the comparison must catch it).
        await File.WriteAllTextAsync(Path.Combine(Source, "changed.txt"), "after, longer", Ct);
        var tampered = Path.Combine(Source, "tampered.txt");
        var time = File.GetLastWriteTimeUtc(tampered);
        await File.WriteAllTextAsync(tampered, "ORIGINAL", Ct);
        File.SetLastWriteTimeUtc(tampered, time);

        var outcome = await RealRunner().VerifyAsync(Test(10), new FakeJobSecrets(), Ct);

        outcome.Succeeded.Should().BeTrue(outcome.Message);
        var report = outcome.RestoreTest!;
        report.CandidateFiles.Should().Be(4);
        report.TemporaryFilesLeft.Should().BeFalse();
        report.SnapshotId.Should().Be((await SnapshotIdsAsync()).Single());
        report.Files.ToDictionary(f => Path.GetFileName(f.Path), f => f.Result).Should().BeEquivalentTo(new Dictionary<string, RestoreTestResult>
        {
            ["same.txt"] = RestoreTestResult.Identical,
            ["readonly.txt"] = RestoreTestResult.Identical,
            ["changed.txt"] = RestoreTestResult.Verified,
            ["tampered.txt"] = RestoreTestResult.Different,
        });
        report.Files.Should().OnlyContain(f => f.Path.StartsWith(Source + "/", StringComparison.Ordinal) && f.SnapshotId == report.SnapshotId);
        AssertNoTemporaryFile();
    }

    [Fact]
    public async Task ARestoreTest_DrawsItsSample_AmongEveryFile_OfTheLatestSnapshotOfEachKind()
    {
        SkipUnlessReal();
        for (var i = 0; i < 30; i++)
        {
            await File.WriteAllTextAsync(Path.Combine(Source, $"f{i:00}.txt"), $"file {i}", Ct);
        }

        await ResticAsync("init");
        await BackUpSourceAsync();
        await BackUpSourceAsync();
        await ResticAsync("backup", "--tag", $"bh-job:{JobId}", "--tag", "bh-db:0193c6a4-0000-7000-8000-0000000000d1/shop", "--stdin-filename", "mariadb/x/shop.sql", "--stdin-from-command", "--", "/bin/echo", "dump");
        await BackUpSourceAsync($"bh-job:{Guid.NewGuid()}");

        var outcome = await RealRunner().VerifyAsync(Test(5), new FakeJobSecrets(), Ct);

        outcome.Succeeded.Should().BeTrue(outcome.Message);
        outcome.RestoreTest!.CandidateFiles.Should().Be(31, "30 files of the newest path snapshot and the dump; not the older snapshot nor another job's");
        outcome.RestoreTest.Files.Should().HaveCount(5).And.OnlyContain(f => f.Result == RestoreTestResult.Identical || f.Result == RestoreTestResult.Verified);
        AssertNoTemporaryFile();
    }

    [Fact]
    public async Task ARestoreTest_OfAJobWithoutSnapshot_Fails()
    {
        SkipUnlessReal();
        await ResticAsync("init");

        var outcome = await RealRunner().VerifyAsync(Test(), new FakeJobSecrets(), Ct);

        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("no snapshot");
    }

    [Fact]
    public async Task ACancelledRestoreTest_LeavesNothing()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        var snapshot = new string('a', 64);
        var started = Path.Combine(_directory, "restore-started");
        FakeTool.Script(_directory, "restic", $$"""
            cmd=''; t=''; previous=''
            for a in "$@"; do
              case "$a" in snapshots|ls|restore) [ -z "$cmd" ] && cmd="$a";; esac
              [ "$previous" = '--target' ] && t="$a"
              previous="$a"
            done
            case "$cmd" in
              snapshots) printf '%s\n' '[{"group_key":{},"snapshots":[{"time":"2026-12-10T10:00:00Z","tree":"t","paths":["/srv"],"hostname":"h","tags":["bh-job:{{JobId}}"],"id":"{{snapshot}}"}]}]';;
              ls) printf '%s\n' '{"name":"a","type":"file","path":"/srv/a","size":5,"mtime":"2026-12-10T10:00:00Z","struct_type":"node"}';;
              restore) /bin/mkdir -p "$t/srv" && printf 'hello' > "$t/srv/a" && /usr/bin/touch '{{started}}' && /bin/sleep 30;;
            esac
            """);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var runner = Runner();

        var test = runner.VerifyAsync(Test(1), new FakeJobSecrets(), cancellation.Token);
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!File.Exists(started) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50, Ct);
        }

        File.Exists(started).Should().BeTrue();
        await cancellation.CancelAsync();
        var cancelled = () => test;

        await cancelled.Should().ThrowAsync<OperationCanceledException>();
        AssertNoTemporaryFile();
    }

    [Fact]
    public async Task ALeftoverFolder_IsDeletedAtStart_EvenWithReadOnlyContent()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix rights.");
        var leftover = Path.Combine(VerifyRoot, Guid.NewGuid().ToString("N"), "aaaaaaaa", "srv");
        Directory.CreateDirectory(leftover);
        await File.WriteAllTextAsync(Path.Combine(leftover, "a"), "x", Ct);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(leftover, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }

        Runner().PurgeLeftovers();

        AssertNoTemporaryFile();
    }

    /// <summary>Acceptance criterion « une demande de suppression ... » (agent side): young, foreign or unknown snapshots are refused, nothing is deleted.</summary>
    [Fact]
    public async Task ARealDeletion_RefusesYoungForeignOrUnknownSnapshots_ThenDeletesAndPrunes()
    {
        SkipUnlessReal();
        await File.WriteAllTextAsync(Path.Combine(Source, "a.txt"), "first", Ct);
        await ResticAsync("init");
        await BackUpSourceAsync();
        await File.WriteAllTextAsync(Path.Combine(Source, "a.txt"), "second", Ct);
        await BackUpSourceAsync();
        await BackUpSourceAsync($"bh-job:{Guid.NewGuid()}");
        var ids = await SnapshotIdsAsync();
        var snapshots = BackupHub.Agent.Snapshots.SnapshotCommands.ParseSnapshots(await ResticAsync("snapshots", "--json"), null)!.Snapshots;
        var foreign = snapshots.Single(s => !s.Tags.Contains($"bh-job:{JobId}")).Id;
        var oldest = snapshots.Single(s => s.Id != foreign && s.TimeUnixMs == snapshots.Where(x => x.Id != foreign).Min(x => x.TimeUnixMs)).Id;
        var later = new ShiftedTime(TimeSpan.FromDays(10));

        var young = await RealRunner().ForgetAsync(Deletion(7, oldest), new FakeJobSecrets(), Ct);
        young.Succeeded.Should().BeFalse();
        young.Message.Should().Contain("younger than 7 days");

        var notMine = await RealRunner(later).ForgetAsync(Deletion(7, oldest, foreign), new FakeJobSecrets(), Ct);
        notMine.Succeeded.Should().BeFalse();
        notMine.Message.Should().Contain("not this job's");

        var unknown = await RealRunner(later).ForgetAsync(Deletion(7, oldest, new string('f', 64)), new FakeJobSecrets(), Ct);
        unknown.Succeeded.Should().BeFalse();
        (await SnapshotIdsAsync()).Should().HaveCount(3, "a refused request deletes nothing");

        var deleted = await RealRunner(later).ForgetAsync(Deletion(7, oldest), new FakeJobSecrets(), Ct);
        deleted.Succeeded.Should().BeTrue(deleted.Message);
        deleted.Message.Should().BeNull("the prune succeeded");
        (await SnapshotIdsAsync()).Should().BeEquivalentTo(ids.Where(i => i != oldest));
    }

    [Fact]
    public async Task AFailedPrune_LeavesTheDeletionSucceeded_WithAWarning()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        var snapshot = new string('a', 64);
        FakeTool.Script(_directory, "restic", $$"""
            printf '%s\n' "=== restic" "$@" >> '{{CallsFile}}'
            for a in "$@"; do
              case "$a" in
                snapshots) printf '%s\n' '[{"time":"2026-01-01T00:00:00Z","tree":"t","paths":["/srv"],"hostname":"h","tags":["bh-job:{{JobId}}"],"id":"{{snapshot}}"}]'; exit 0;;
                forget) exit 0;;
                prune) printf '%s\n' '{"message_type":"exit_error","code":1,"message":"Fatal: network down"}' >&2; exit 1;;
              esac
            done
            exit 2
            """);

        var outcome = await Runner().ForgetAsync(Deletion(7, snapshot), new FakeJobSecrets(), Ct);

        outcome.Succeeded.Should().BeTrue();
        outcome.Message.Should().Contain("the prune failed").And.Contain("network down");
        var calls = await File.ReadAllTextAsync(CallsFile, Ct);
        calls.Should().Contain($"--no-lock\nsnapshots\n--\n{snapshot}\n").And.Contain($"forget\n--\n{snapshot}\n").And.Contain("prune\n");
        calls.Should().NotContain(JobSecretsTests.Password);
    }

    [Fact]
    public async Task ARefusedSecret_FailsTheOperation_BeforeRestic()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        FakeTool.Script(_directory, "restic", $"printf 'called' > '{CallsFile}'\nexit 0");

        var outcome = await Runner().CheckAsync(Check(), new FakeJobSecrets(new RpcException(new Status(StatusCode.PermissionDenied, "no"))), Ct);

        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("PermissionDenied");
        File.Exists(CallsFile).Should().BeFalse();
    }

    private sealed class FakeJobSecrets(RpcException? error = null) : IJobSecretsClient
    {
        public List<(Guid JobId, Guid RunId)> Calls { get; } = [];

        public Task<GetJobSecretsResponse> GetAsync(Guid jobId, Guid runId, CancellationToken cancellationToken)
        {
            Calls.Add((jobId, runId));
            return error is null ? Task.FromResult(JobSecretsTests.Valid()) : Task.FromException<GetJobSecretsResponse>(error);
        }
    }

    private sealed class ShiftedTime(TimeSpan shift) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + shift;
    }
}
