using BackupHub.Agent.Configuration;
using BackupHub.Agent.Jobs;
using BackupHub.Agent.Processes;
using BackupHub.Agent.Snapshots;
using BackupHub.Agent.Tests.Jobs;
using BackupHub.Agent.Tools;
using BackupHub.Contracts.V1;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BackupHub.Agent.Tests.Snapshots;

/// <summary>
/// Phase 07, sub-step 07a-1 (F21, F24): the snapshot readings. A fake restic checks the arguments, the secrets and
/// the errors; a real restic (CI Linux) checks the listing of a real repository and that the comparison matches
/// <c>restic diff</c> on the command line (acceptance criterion).
/// </summary>
public sealed class SnapshotReaderTests : IDisposable
{
    private static readonly Guid JobId = Guid.Parse("0193c6a4-0000-7000-8000-000000000071");
    private static readonly Guid OtherJobId = Guid.Parse("0193c6a4-0000-7000-8000-000000000072");
    private static readonly Guid InstanceId = Guid.Parse("0193c6a4-0000-7000-8000-0000000000db");

    private readonly string _directory = Directory.CreateTempSubdirectory("bh-snapshots-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Calls => Path.Combine(_directory, "calls");

    private string Repository => Path.Combine(_directory, "repository");

    private string Source => Path.Combine(_directory, "source");

    private static string? ResticPath =>
        new[] { Environment.GetEnvironmentVariable("BACKUPHUB_TEST_RESTIC"), "/usr/local/bin/restic", "/usr/bin/restic" }
            .FirstOrDefault(p => !string.IsNullOrEmpty(p) && File.Exists(p));

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private SnapshotReader Reader(string resticPath, TimeSpan? timeout = null)
    {
        var options = Options.Create(new AgentOptions
        {
            DataDirectory = Path.Combine(_directory, "data"),
            ResticPath = resticPath,
            // Any existing file: the readings never run rclone themselves.
            RclonePath = resticPath,
        });
        return new SnapshotReader(options, new ToolVersionDetector(options, NullLogger<ToolVersionDetector>.Instance), NullLogger<SnapshotReader>.Instance)
        {
            Timeout = timeout ?? TimeSpan.FromMinutes(1),
        };
    }

    /// <summary>restic records its arguments and its environment, then answers as told.</summary>
    private SnapshotReader Fake(string body, TimeSpan? timeout = null) =>
        Reader(FakeTool.Script(_directory, "restic", $"""
            echo "restic $@" >> "{Calls}"
            export -p >> "{Calls}"
            {body}
            """), timeout);

    private static async Task<CommandResponse> ListAsync(SnapshotReader reader, ListSnapshots message, IJobSecretsClient? secrets = null)
    {
        var response = new CommandResponse { CorrelationId = "snapshots-1" };
        await reader.ListAsync(response, message, secrets ?? new Secrets(), Ct);
        return response;
    }

    private static async Task<CommandResponse> LsAsync(SnapshotReader reader, string snapshot, string path, uint pageSize = 0, string pageToken = "")
    {
        var response = new CommandResponse { CorrelationId = "snapshots-2" };
        await reader.ListDirectoryAsync(
            response,
            new ListSnapshotDirectory { JobId = JobId.ToString(), SnapshotId = snapshot, Path = path, PageSize = pageSize, PageToken = pageToken },
            new Secrets(),
            Ct);
        return response;
    }

    private static async Task<CommandResponse> DiffAsync(SnapshotReader reader, string from, string to)
    {
        var response = new CommandResponse { CorrelationId = "snapshots-3" };
        await reader.DiffAsync(response, new DiffSnapshots { JobId = JobId.ToString(), FromSnapshotId = from, ToSnapshotId = to }, new Secrets(), Ct);
        return response;
    }

    [Fact]
    public async Task TheList_ReadsWithoutALock_WithTheSecretsInTheEnvironmentOnly()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        var id = new string('a', 64);
        var reader = Fake($$"""echo '[{"time":"2026-12-11T08:00:00Z","paths":["/srv"],"hostname":"vm","tags":["bh-job:{{JobId}}"],"id":"{{id}}"}]'""");

        var response = await ListAsync(reader, new ListSnapshots { JobId = JobId.ToString() });

        response.Status.Should().Be(ResponseStatus.Ok, response.Message);
        response.Snapshots.Snapshots.Select(s => s.Id).Should().Equal(id);
        var calls = await File.ReadAllTextAsync(Calls, Ct);
        calls.Should().Contain($"-r {JobSecretsTests.Repository}").And.Contain($"--json --no-lock snapshots --tag bh-job:{JobId}");
        calls.Should().Contain("RESTIC_PASSWORD");
        calls.Split('\n').Single(l => l.StartsWith("restic ", StringComparison.Ordinal)).Should().NotContain(JobSecretsTests.Password);
    }

    [Fact]
    public async Task ARequestOutOfRule_IsRefused_BeforeTheSecrets()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        var reader = Fake("exit 0");
        var secrets = new Secrets();

        (await ListAsync(reader, new ListSnapshots { JobId = JobId.ToString(), Kind = SnapshotKind.Database }, secrets)).Status.Should().Be(ResponseStatus.ErrorInvalid);
        (await LsAsync(reader, "latest", "/")).Status.Should().Be(ResponseStatus.ErrorInvalid);
        (await LsAsync(reader, "d4e07ee9", "/srv/../etc")).Status.Should().Be(ResponseStatus.ErrorInvalid);
        (await LsAsync(reader, "d4e07ee9", "/srv", pageToken: "altered")).Status.Should().Be(ResponseStatus.ErrorInvalid);
        (await DiffAsync(reader, "d4e07ee9", "--help")).Status.Should().Be(ResponseStatus.ErrorInvalid);

        secrets.Calls.Should().Be(0);
        File.Exists(Calls).Should().BeFalse();
    }

    [Fact]
    public async Task RefusedSecrets_EndTheRequest_WithoutRestic()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        var reader = Fake("exit 0");

        var response = await ListAsync(reader, new ListSnapshots { JobId = JobId.ToString() }, new Secrets(new RpcException(new Status(StatusCode.PermissionDenied, "no"))));

        response.Status.Should().Be(ResponseStatus.ErrorInternal);
        response.Message.Should().Contain("PermissionDenied");
        File.Exists(Calls).Should().BeFalse();
    }

    [Theory]
    [InlineData("exit 10", ResponseStatus.ErrorNotFound, "does not exist yet")]
    [InlineData("""echo '{"message_type":"exit_error","code":1,"message":"no matching ID found for prefix \"deadbeef\""}' >&2; exit 1""", ResponseStatus.ErrorNotFound, "No such snapshot")]
    [InlineData("echo 'Fatal: wrong password or no key found' >&2; exit 12", ResponseStatus.ErrorInternal, "wrong password")]
    [InlineData("echo 'not json'", ResponseStatus.ErrorInternal, "could not be read")]
    public async Task ResticFailures_AreAnswered(string body, ResponseStatus status, string message)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");

        var response = await ListAsync(Fake(body), new ListSnapshots { JobId = JobId.ToString() });

        response.Status.Should().Be(status);
        response.Message.Should().Contain(message);
        response.Message.Should().NotContain(JobSecretsTests.Password);
    }

    [Fact]
    public async Task ResticPastItsTimeout_IsStopped()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");

        var response = await ListAsync(Fake("exec /bin/sleep 30", TimeSpan.FromMilliseconds(300)), new ListSnapshots { JobId = JobId.ToString() });

        response.Status.Should().Be(ResponseStatus.ErrorInternal);
        response.Message.Should().Contain("did not finish");
    }

    [Fact]
    public async Task ASnapshotOfAnotherJob_IsNotListed()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        var id = new string('b', 64);
        var reader = Fake($$"""
            echo '{"time":"2026-12-11T08:00:00Z","paths":["/srv"],"tags":["bh-job:{{OtherJobId}}"],"id":"{{id}}","struct_type":"snapshot"}'
            echo '{"name":"secret.txt","type":"file","path":"/srv/secret.txt","size":5,"struct_type":"node"}'
            """);

        var response = await LsAsync(reader, "bbbbbbbb", "/");

        response.Status.Should().Be(ResponseStatus.ErrorNotFound);
        response.ResultCase.Should().Be(CommandResponse.ResultOneofCase.None);
    }

    private static void SkipUnlessReal()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "A Linux restic with a local repository.");
        Assert.SkipWhen(ResticPath is null, "restic is not installed (BACKUPHUB_TEST_RESTIC).");
    }

    /// <summary>The agent's global arguments name an rclone repository: the wrapper swaps it for the local one.</summary>
    private SnapshotReader RealReader() =>
        Reader(FakeTool.Script(_directory, "restic-local", $"shift 4\nexec '{ResticPath}' -r '{Repository}' \"$@\""));

    private async Task<ChildProcessResult> ResticAsync(params string[] arguments)
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["RESTIC_PASSWORD"] = JobSecretsTests.Password,
            ["RESTIC_CACHE_DIR"] = Path.Combine(_directory, "cache"),
        };
        var result = await ChildProcessRunner.RunAsync(new ChildProcessStart(ResticPath!, ["-r", Repository, .. arguments], environment, TimeSpan.FromMinutes(2)), Ct);
        result.ExitCode.Should().Be(0, result.StandardError);
        return result;
    }

    /// <summary>Two backups of the job, then one of another job: the ids of the job's snapshots, oldest first.</summary>
    private async Task<(string First, string Second, string Other)> BackUpAsync()
    {
        Directory.CreateDirectory(Path.Combine(Source, "sub"));
        Directory.CreateDirectory(Path.Combine(Source, "keep"));
        await File.WriteAllTextAsync(Path.Combine(Source, "a.txt"), "a", Ct);
        await File.WriteAllTextAsync(Path.Combine(Source, "sub", "b.txt"), "b", Ct);
        for (var i = 0; i < 5; i++)
        {
            await File.WriteAllTextAsync(Path.Combine(Source, "keep", $"f{i}.txt"), new string('x', i + 1), Ct);
        }

        await ResticAsync("init");
        await ResticAsync("backup", "--tag", $"bh-job:{JobId}", "--", Source);
        await File.AppendAllTextAsync(Path.Combine(Source, "a.txt"), "changed", Ct);
        File.Delete(Path.Combine(Source, "sub", "b.txt"));
        await File.WriteAllTextAsync(Path.Combine(Source, "c.txt"), "c", Ct);
        Directory.CreateDirectory(Path.Combine(Source, "newdir"));
        await ResticAsync("backup", "--tag", $"bh-job:{JobId}", "--tag", $"bh-db:{InstanceId}/shop", "--", Source);
        await ResticAsync("backup", "--tag", $"bh-job:{OtherJobId}", "--", Source);
        var snapshots = SnapshotCommands.ParseSnapshots((await ResticAsync("snapshots", "--json")).StandardOutput, null)!.Snapshots;
        var ordered = snapshots.OrderBy(s => s.TimeUnixMs).Select(s => s.Id).ToList();
        return (ordered[0], ordered[1], ordered[2]);
    }

    [Fact]
    public async Task ARealRepository_IsListed_ByKind()
    {
        SkipUnlessReal();
        var (first, second, _) = await BackUpAsync();
        var reader = RealReader();

        var all = await ListAsync(reader, new ListSnapshots { JobId = JobId.ToString() });
        all.Status.Should().Be(ResponseStatus.Ok, all.Message);
        all.Snapshots.Snapshots.Select(s => s.Id).Should().Equal(second, first);
        all.Snapshots.Snapshots[0].Paths.Should().Equal(Source);
        all.Snapshots.Snapshots[0].Parent.Should().Be(first);
        all.Snapshots.Snapshots[0].HasTotalFilesProcessed.Should().BeTrue();

        (await ListAsync(reader, new ListSnapshots { JobId = JobId.ToString(), Kind = SnapshotKind.Paths })).Snapshots.Snapshots.Select(s => s.Id).Should().Equal(first);
        (await ListAsync(reader, new ListSnapshots { JobId = JobId.ToString(), Kind = SnapshotKind.Database, InstanceId = InstanceId.ToString(), Database = "shop" }))
            .Snapshots.Snapshots.Select(s => s.Id).Should().Equal(second);
        (await ListAsync(reader, new ListSnapshots { JobId = JobId.ToString(), Kind = SnapshotKind.Database, InstanceId = InstanceId.ToString(), Database = "other" }))
            .Snapshots.Snapshots.Should().BeEmpty();
    }

    [Fact]
    public async Task ARealSnapshot_IsBrowsedOneLevelAtATime_InPages()
    {
        SkipUnlessReal();
        var (first, _, other) = await BackUpAsync();
        var reader = RealReader();

        var root = await LsAsync(reader, first, "/");
        root.Status.Should().Be(ResponseStatus.Ok, root.Message);
        root.SnapshotDirectory.Path.Should().Be("/");
        root.SnapshotDirectory.Entries.Should().ContainSingle().Which.Type.Should().Be(FsEntryType.Directory);

        var source = await LsAsync(reader, first, Source);
        source.Status.Should().Be(ResponseStatus.Ok, source.Message);
        source.SnapshotDirectory.Entries.Select(e => (e.Name, e.Type)).Should().Equal(
            ("keep", FsEntryType.Directory), ("sub", FsEntryType.Directory), ("a.txt", FsEntryType.File));
        source.SnapshotDirectory.Entries[2].SizeBytes.Should().Be(1);

        var names = new List<string>();
        var token = string.Empty;
        do
        {
            var page = await LsAsync(reader, first[..8], Path.Combine(Source, "keep"), pageSize: 2, pageToken: token);
            page.Status.Should().Be(ResponseStatus.Ok, page.Message);
            page.SnapshotDirectory.Entries.Count.Should().BeLessThanOrEqualTo(2);
            names.AddRange(page.SnapshotDirectory.Entries.Select(e => e.Name));
            token = page.SnapshotDirectory.NextPageToken;
        }
        while (token.Length > 0);

        names.Should().Equal("f0.txt", "f1.txt", "f2.txt", "f3.txt", "f4.txt");

        (await LsAsync(reader, first, Path.Combine(Source, "a.txt"))).Status.Should().Be(ResponseStatus.ErrorInvalid);
        (await LsAsync(reader, first, Path.Combine(Source, "missing"))).Status.Should().Be(ResponseStatus.ErrorNotFound);
        (await LsAsync(reader, "deadbeef", "/")).Status.Should().Be(ResponseStatus.ErrorNotFound);
        (await LsAsync(reader, other, "/")).Status.Should().Be(ResponseStatus.ErrorNotFound);
    }

    [Fact]
    public async Task TheComparison_MatchesResticDiffOnTheCommandLine()
    {
        SkipUnlessReal();
        var (first, second, other) = await BackUpAsync();
        var reader = RealReader();

        var response = await DiffAsync(reader, first, second);

        response.Status.Should().Be(ResponseStatus.Ok, response.Message);
        var text = (await ResticAsync("diff", first, second)).StandardOutput;
        var expected = text.Split('\n')
            .Where(l => l.Length > 5 && l[0] is '+' or '-' or 'M' or 'T' or 'U' && l[1] == ' ')
            .Select(l => (l[0].ToString(), l[1..].Trim()))
            .ToList();
        expected.Should().NotBeEmpty();
        response.SnapshotDiff.Changes.Select(c => (Modifier(c.Kind), c.Path)).Should().Equal(expected);
        text.Should().Contain($"{response.SnapshotDiff.AddedFiles} new").And.Contain($"{response.SnapshotDiff.RemovedFiles} removed")
            .And.Contain($"{response.SnapshotDiff.ChangedFiles} changed");
        response.SnapshotDiff.AddedBytes.Should().BePositive();

        (await DiffAsync(reader, first, other)).Status.Should().Be(ResponseStatus.ErrorNotFound);
        (await DiffAsync(reader, first, "deadbeef")).Status.Should().Be(ResponseStatus.ErrorNotFound);
    }

    private static string Modifier(SnapshotChangeKind kind) => kind switch
    {
        SnapshotChangeKind.Added => "+",
        SnapshotChangeKind.Removed => "-",
        SnapshotChangeKind.Modified => "M",
        SnapshotChangeKind.TypeChanged => "T",
        _ => "U",
    };

    private sealed class Secrets(RpcException? error = null) : IJobSecretsClient
    {
        public int Calls { get; private set; }

        public Task<GetJobSecretsResponse> GetAsync(Guid jobId, Guid runId, CancellationToken cancellationToken)
        {
            Calls++;
            return error is null ? Task.FromResult(JobSecretsTests.Valid()) : Task.FromException<GetJobSecretsResponse>(error);
        }
    }
}
