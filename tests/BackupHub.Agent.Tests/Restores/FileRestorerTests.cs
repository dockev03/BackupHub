using System.Security.Cryptography;
using BackupHub.Agent.Configuration;
using BackupHub.Agent.Processes;
using BackupHub.Agent.Restores;
using BackupHub.Agent.Tests.Databases;
using BackupHub.Agent.Tests.Jobs;
using BackupHub.Agent.Tools;
using BackupHub.Contracts.V1;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BackupHub.Agent.Tests.Restores;

/// <summary>
/// Sub-step 07a-2 (F21, F25): a file restore lands in a new private folder under the local <c>restoreDirectory</c>,
/// never elsewhere. Local refusals come before any secret; the snapshot must carry the job's tag; the secrets of the
/// source repository are never written on the target agent. A fake restic checks the arguments and the errors; a real
/// restic (CI Linux) checks that the restored files are identical (acceptance criteria).
/// </summary>
public sealed class FileRestorerTests : IDisposable
{
    private static readonly Guid RestoreId = FileRestoreCommandsTests.RestoreId;
    private static readonly Guid JobId = FileRestoreCommandsTests.JobId;
    private static readonly Guid OtherJobId = Guid.Parse("0193c6a4-0000-7000-8000-000000000072");
    private const string SnapshotId = "0123abcd";
    private const string FullSnapshotId = "0123abcd00000000000000000000000000000000000000000000000000000000";

    private readonly string _directory = Directory.CreateTempSubdirectory("bh-file-restore-").FullName;

    public FileRestorerTests()
    {
        FakeTool.Script(_directory, "rclone", "exit 0");
        Fake();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string CallsFile => Path.Combine(_directory, "calls");

    private string RestoreRoot => Path.Combine(_directory, "restore");

    private string DataDirectory => Path.Combine(_directory, "data");

    private string Repository => Path.Combine(_directory, "repository");

    private string Source => Path.Combine(_directory, "source");

    private static string? ResticPath =>
        new[] { Environment.GetEnvironmentVariable("BACKUPHUB_TEST_RESTIC"), "/usr/local/bin/restic", "/usr/bin/restic" }
            .FirstOrDefault(p => !string.IsNullOrEmpty(p) && File.Exists(p));

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static string SnapshotsJson(Guid job) =>
        $$"""[{"time":"2026-12-11T10:00:00Z","tree":"t","paths":["/home"],"hostname":"h","tags":["bh-job:{{job}}"],"id":"{{FullSnapshotId}}","short_id":"0123abcd"}]""";

    /// <summary>
    /// A fake restic: records its arguments and environment, answers <c>snapshots</c> with <paramref name="snapshots"/>,
    /// and runs <paramref name="restore"/> for <c>restore</c> (<c>$t</c> is the target folder).
    /// </summary>
    private void Fake(string? snapshots = null, string? restore = null) => FakeTool.Script(_directory, "restic", $$"""
        printf '%s\n' "=== restic" "$@" >> '{{CallsFile}}'
        export -p >> '{{CallsFile}}.env'
        cmd=''; t=''; previous=''
        for a in "$@"; do
          case "$a" in snapshots|restore) [ -z "$cmd" ] && cmd="$a";; esac
          [ "$previous" = '--target' ] && t="$a"
          previous="$a"
        done
        if [ "$cmd" = snapshots ]; then
          {{snapshots ?? $"printf '%s\\n' '{SnapshotsJson(JobId)}'"}}
          exit 0
        fi
        {{restore ?? """
          /bin/mkdir -p "$t/home" && printf 'hello' > "$t/home/a.txt"
          printf '%s\n' '{"message_type":"status","percent_done":1}' '{"message_type":"summary","total_files":1,"files_restored":2,"total_bytes":5,"bytes_restored":5}'
          exit 0
          """}}
        """);

    private FileRestorer Restorer(bool withRestoreDirectory = true, string? restic = null)
    {
        var options = Options.Create(new AgentOptions
        {
            DataDirectory = DataDirectory,
            RestoreDirectory = withRestoreDirectory ? RestoreRoot : null,
            ResticPath = restic ?? Path.Combine(_directory, "restic"),
            RclonePath = Path.Combine(_directory, "rclone"),
        });
        return new FileRestorer(options, new ToolVersionDetector(options, NullLogger<ToolVersionDetector>.Instance), TimeProvider.System, NullLogger<FileRestorer>.Instance)
        {
            StopGracePeriod = TimeSpan.FromSeconds(1),
        };
    }

    private static FileRestoreRequest Request(string snapshot = SnapshotId, params string[] paths) =>
        FileRestoreCommands.TryCreate(FileRestoreCommandsTests.Message(snapshot, paths), out var error) ?? throw new InvalidOperationException(error);

    private static DatabaseRestorerTests.FakeRestoreSecrets Secrets(Action<GetJobSecretsResponse>? change = null)
    {
        var response = JobSecretsTests.Valid();
        change?.Invoke(response);
        return new DatabaseRestorerTests.FakeRestoreSecrets(response);
    }

    private async Task<string> CallsAsync() => File.Exists(CallsFile) ? await File.ReadAllTextAsync(CallsFile, Ct) : string.Empty;

    private async Task<(FileRestoreOutcome Outcome, string Directory)> RestoreAsync(FileRestorer restorer, FileRestoreRequest request, DatabaseRestorerTests.FakeRestoreSecrets secrets)
    {
        var directory = restorer.PlanDirectory(request) ?? Path.Combine(RestoreRoot, "unplanned");
        return (await restorer.RunAsync(request, directory, secrets, Ct), directory);
    }

    [Fact]
    public async Task TheFiles_LandInANewPrivateFolder_UnderTheRestoreDirectory()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        var secrets = Secrets();

        var (outcome, directory) = await RestoreAsync(Restorer(), Request(SnapshotId, "/home"), secrets);

        outcome.Succeeded.Should().BeTrue(outcome.Message);
        outcome.Entries.Should().Be(2);
        outcome.Bytes.Should().Be(5);
        Path.GetDirectoryName(directory).Should().Be(RestoreRoot);
        Path.GetFileName(directory).Should().MatchRegex(@"^\d{8}-\d{6}-0193c6a4$");
        (await File.ReadAllTextAsync(Path.Combine(directory, "home", "a.txt"), Ct)).Should().Be("hello");
        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(directory).Should().Be(FileRestorer.PrivateDirectoryMode);
        }

        secrets.Calls.Should().Be(1);

        var calls = await CallsAsync();
        calls.Should().Contain($"snapshots\n--\n{SnapshotId}\n");
        calls.Should().Contain($"restore\n--target\n{directory}\n--include\n/home\n--\n{SnapshotId}\n");
        calls.Should().NotContain(JobSecretsTests.Password).And.NotContain("--overwrite").And.NotContain("--delete");
        (await File.ReadAllTextAsync(CallsFile + ".env", Ct)).Should().Contain(JobSecretsTests.Password);
    }

    [Fact]
    public async Task TheSourceSecrets_AreNeverWrittenOnTheAgent()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");

        var (outcome, _) = await RestoreAsync(Restorer(), Request(), Secrets());

        outcome.Succeeded.Should().BeTrue(outcome.Message);
        File.Exists(Path.Combine(DataDirectory, "job-secrets.bin")).Should().BeFalse();
        foreach (var file in Directory.EnumerateFiles(DataDirectory, "*", SearchOption.AllDirectories))
        {
            (await File.ReadAllTextAsync(file, Ct)).Should().NotContain(JobSecretsTests.Password, file);
        }
    }

    [Fact]
    public async Task WithoutRestoreDirectory_NothingIsPlanned_NorAsked()
    {
        var restorer = Restorer(withRestoreDirectory: false);
        var secrets = Secrets();

        restorer.PlanDirectory(Request()).Should().BeNull();
        var outcome = await restorer.RunAsync(Request(), Path.Combine(_directory, "elsewhere", "x"), secrets, Ct);

        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("restoreDirectory");
        secrets.Calls.Should().Be(0);
        (await CallsAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData("..")]
    [InlineData("../outside")]
    [InlineData("sub/deeper")]
    public async Task AFolderThatIsNotDirectlyUnderTheRestoreDirectory_IsRefused(string relative)
    {
        var secrets = Secrets();

        var outcome = await Restorer().RunAsync(Request(), Path.GetFullPath(Path.Combine(RestoreRoot, relative)), secrets, Ct);

        outcome.Succeeded.Should().BeFalse();
        secrets.Calls.Should().Be(0);
        (await CallsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task AnExistingFolder_IsNeverWritten()
    {
        var restorer = Restorer();
        var directory = restorer.PlanDirectory(Request())!;
        Directory.CreateDirectory(directory);
        var secrets = Secrets();

        var outcome = await restorer.RunAsync(Request(), directory, secrets, Ct);

        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("already exists");
        secrets.Calls.Should().Be(0);
        Directory.EnumerateFileSystemEntries(directory).Should().BeEmpty();
    }

    [Fact]
    public async Task ASnapshotOfAnotherJob_IsNotRestored()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        Fake(snapshots: $"printf '%s\\n' '{SnapshotsJson(OtherJobId)}'");

        var (outcome, directory) = await RestoreAsync(Restorer(), Request(), Secrets());

        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Be("No such snapshot for this job.");
        (await CallsAsync()).Should().NotContain("restore\n");
        Directory.Exists(directory).Should().BeFalse();
    }

    [Theory]
    [InlineData("echo 'Fatal: no matching ID found for prefix \"0123abcd\"' >&2; exit 1", "No such snapshot for this job.")]
    [InlineData("exit 10", "The repository does not exist yet: no run created it.")]
    [InlineData("printf '%s\\n' '[]'; exit 0", "No such snapshot for this job.")]
    public async Task AnUnknownSnapshot_IsNotRestored(string snapshots, string message)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        Fake(snapshots: snapshots.Replace("exit 0", string.Empty, StringComparison.Ordinal));

        var (outcome, directory) = await RestoreAsync(Restorer(), Request(), Secrets());

        outcome.Message.Should().Be(message);
        Directory.Exists(directory).Should().BeFalse();
    }

    [Fact]
    public async Task ADatabasePassword_InTheSecrets_IsRefused()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");

        var (outcome, _) = await RestoreAsync(Restorer(), Request(), Secrets(r => r.DatabasePasswords[Guid.NewGuid().ToString()] = "db-password"));

        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("does not accept");
        (await CallsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task RefusedSecrets_FailTheRestore()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        var refused = new DatabaseRestorerTests.FakeRestoreSecrets(null, new RpcException(new Status(StatusCode.PermissionDenied, "No.")));

        var (outcome, directory) = await RestoreAsync(Restorer(), Request(), refused);

        outcome.Message.Should().Contain("PermissionDenied");
        (await CallsAsync()).Should().BeEmpty();
        Directory.Exists(directory).Should().BeFalse();
    }

    [Fact]
    public async Task NothingMatched_FailsTheRestore_AndRemovesTheEmptyFolder()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        Fake(restore: """printf '%s\n' '{"message_type":"summary"}'""");

        var (outcome, directory) = await RestoreAsync(Restorer(), Request(SnapshotId, "/nope"), Secrets());

        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("None of the selected paths");
        Directory.Exists(directory).Should().BeFalse();
    }

    [Fact]
    public async Task AFailingRestic_FailsTheRestore_WithAMaskedMessage()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        Fake(restore: $$"""
            printf '%s\n' '{"message_type":"exit_error","code":1,"message":"Fatal: wrong password {{JobSecretsTests.Password}}"}' >&2
            exit 1
            """);

        var (outcome, directory) = await RestoreAsync(Restorer(), Request(), Secrets());

        outcome.Succeeded.Should().BeFalse();
        outcome.Message.Should().Contain("Fatal: wrong password ***").And.Contain(directory).And.NotContain(JobSecretsTests.Password);
    }

    [Fact]
    public async Task Cancelling_StopsRestic()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        Fake(restore: "/bin/sleep 30");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var restorer = Restorer();
        var request = Request();
        var directory = restorer.PlanDirectory(request)!;

        var run = restorer.RunAsync(request, directory, Secrets(), cancellation.Token);
        await WaitForAsync(async () => (await CallsAsync()).Contains("restore\n", StringComparison.Ordinal));
        await cancellation.CancelAsync();

        var act = async () => await run;
        (await act.Should().ThrowAsync<OperationCanceledException>()).And.Should().NotBeNull();
        Directory.Exists(directory).Should().BeTrue();
    }

    private static async Task WaitForAsync(Func<Task<bool>> condition)
    {
        for (var i = 0; i < 200 && !await condition(); i++)
        {
            await Task.Delay(50, Ct);
        }
    }

    private static void SkipUnlessReal()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "A Linux restic with a local repository.");
        Assert.SkipWhen(ResticPath is null, "restic is not installed (BACKUPHUB_TEST_RESTIC).");
    }

    private async Task ResticAsync(params string[] arguments)
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["RESTIC_PASSWORD"] = JobSecretsTests.Password,
            ["RESTIC_CACHE_DIR"] = Path.Combine(_directory, "cache"),
        };
        var result = await ChildProcessRunner.RunAsync(new ChildProcessStart(ResticPath!, ["-r", Repository, .. arguments], environment, TimeSpan.FromMinutes(2)), Ct);
        result.ExitCode.Should().Be(0, result.StandardError);
    }

    private static string Sha256(string file)
    {
        using var stream = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    [Fact]
    public async Task ARealFileAndARealFolder_AreRestored_Identical()
    {
        SkipUnlessReal();
        Directory.CreateDirectory(Path.Combine(Source, "docs", "deep"));
        Directory.CreateDirectory(Path.Combine(Source, "other"));
        var random = new byte[300_000];
        RandomNumberGenerator.Fill(random);
        await File.WriteAllBytesAsync(Path.Combine(Source, "single.bin"), random, Ct);
        await File.WriteAllTextAsync(Path.Combine(Source, "docs", "a.txt"), "first file", Ct);
        await File.WriteAllTextAsync(Path.Combine(Source, "docs", "deep", "b.txt"), "second file", Ct);
        await File.WriteAllTextAsync(Path.Combine(Source, "other", "c.txt"), "not selected", Ct);
        await ResticAsync("init");
        await ResticAsync("backup", "--tag", $"bh-job:{JobId}", "--", Source);
        var restorer = Restorer(restic: FakeTool.Script(_directory, "restic-local", $"shift 4\nexec '{ResticPath}' -r '{Repository}' \"$@\""));
        var snapshot = await ShortIdAsync();

        var (file, fileDirectory) = await RestoreAsync(restorer, Request(snapshot, $"{Source}/single.bin"), Secrets());
        file.Succeeded.Should().BeTrue(file.Message);
        Sha256(Path.Join(fileDirectory, Source, "single.bin")).Should().Be(Sha256(Path.Combine(Source, "single.bin")));
        Directory.Exists(Path.Join(fileDirectory, Source, "docs")).Should().BeFalse();

        // Another restore of the same snapshot: a new folder (one second later at least, the name holds the time).
        await Task.Delay(TimeSpan.FromSeconds(1.1), Ct);
        var (folder, folderDirectory) = await RestoreAsync(restorer, Request(snapshot, $"{Source}/docs"), Secrets());
        folder.Succeeded.Should().BeTrue(folder.Message);
        folderDirectory.Should().NotBe(fileDirectory);
        foreach (var relative in new[] { Path.Combine("docs", "a.txt"), Path.Combine("docs", "deep", "b.txt") })
        {
            Sha256(Path.Join(folderDirectory, Source, relative)).Should().Be(Sha256(Path.Combine(Source, relative)), relative);
        }

        File.Exists(Path.Join(folderDirectory, Source, "other", "c.txt")).Should().BeFalse();
        File.Exists(Path.Join(folderDirectory, Source, "single.bin")).Should().BeFalse();

        // Nothing written anywhere else: the restore directory holds the two folders, the source is untouched.
        Directory.EnumerateFileSystemEntries(RestoreRoot).Should().BeEquivalentTo([fileDirectory, folderDirectory]);
        Directory.EnumerateFiles(Source, "*", SearchOption.AllDirectories).Should().HaveCount(4);
    }

    private async Task<string> ShortIdAsync()
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["RESTIC_PASSWORD"] = JobSecretsTests.Password,
            ["RESTIC_CACHE_DIR"] = Path.Combine(_directory, "cache"),
        };
        var result = await ChildProcessRunner.RunAsync(
            new ChildProcessStart(ResticPath!, ["-r", Repository, "snapshots", "--json"], environment, TimeSpan.FromMinutes(1)), Ct);
        return BackupHub.Agent.Snapshots.SnapshotCommands.ParseSnapshots(result.StandardOutput, null)!.Snapshots.Single().Id[..8];
    }
}
