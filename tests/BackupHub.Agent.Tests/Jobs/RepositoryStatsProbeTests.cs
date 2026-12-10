using BackupHub.Agent.Browsing;
using BackupHub.Agent.Configuration;
using BackupHub.Agent.Jobs;
using BackupHub.Agent.Tools;
using BackupHub.Contracts.V1;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BackupHub.Agent.Tests.Jobs;

/// <summary>
/// Phase 05, sub-step 05b (F13): <c>GetRepositoryStats</c> answered with <c>restic stats --mode raw-data</c> and
/// <c>rclone about</c>, secrets in the environment only. Fake tools stand for the real ones.
/// </summary>
public sealed class RepositoryStatsProbeTests : IDisposable
{
    private static readonly Guid JobId = Guid.Parse("0193c6a4-0000-7000-8000-000000000033");

    private const string StatsLine = """{"total_size":5368709120,"total_uncompressed_size":8589934592,"compression_ratio":1.6,"total_blob_count":42,"snapshots_count":12}""";

    private const string AboutJson = """{"total":16106127360,"used":9663676416,"trashed":104857600,"other":0,"free":6442450944}""";

    private readonly string _directory = Directory.CreateTempSubdirectory("bh-stats-").FullName;
    private readonly JobEventOutbox _events = new(NullLogger<JobEventOutbox>.Instance);
    private readonly RunCoordinator _runs;
    private readonly RepositoryStatsProbe _probe;

    public RepositoryStatsProbeTests()
    {
        var options = Options.Create(new AgentOptions
        {
            DataDirectory = Path.Combine(_directory, "data"),
            ResticPath = Path.Combine(_directory, "restic"),
            RclonePath = Path.Combine(_directory, "rclone"),
        });
        var tools = new ToolVersionDetector(options, NullLogger<ToolVersionDetector>.Instance);
        var guard = new PathGuard([_directory], BrowsingExclusions.Default(options.Value.DataDirectory));
        var executor = new BackupExecutor(options, tools, guard, NullLogger<BackupExecutor>.Instance);
        _runs = new RunCoordinator(executor, new HookRunner(options, NullLogger<HookRunner>.Instance), _events, new JobLocalState(), TimeProvider.System, NullLogger<RunCoordinator>.Instance);
        _probe = new RepositoryStatsProbe(options, tools, _runs, NullLogger<RepositoryStatsProbe>.Instance);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Calls => Path.Combine(_directory, "calls");

    public void Dispose()
    {
        _runs.Dispose();
        _events.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    /// <summary>Each tool records its arguments and its environment, then answers as told.</summary>
    private void Tools(string restic, string rclone)
    {
        FakeTool.Script(_directory, "restic", $"""
            echo "restic $@" >> "{Calls}"
            export -p >> "{Calls}"
            {restic}
            """);
        FakeTool.Script(_directory, "rclone", $"""
            echo "rclone $@" >> "{Calls}"
            export -p >> "{Calls}"
            {rclone}
            """);
    }

    private async Task<CommandResponse> ProbeAsync(IJobSecretsClient? secrets = null)
    {
        var response = new CommandResponse { CorrelationId = "stats-1" };
        await _probe.GetAsync(response, JobId, secrets ?? new Secrets(), Ct);
        return response;
    }

    [Fact]
    public async Task TheSizeAndTheQuota_AreRead_WithTheSecretsInTheEnvironmentOnly()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        Tools($"echo '{StatsLine}'; exit 0", $"echo '{AboutJson}'; exit 0");

        var response = await ProbeAsync();

        response.Status.Should().Be(ResponseStatus.Ok, response.Message);
        var stats = response.RepositoryStats;
        stats.StoredBytes.Should().Be(5368709120);
        stats.UncompressedBytes.Should().Be(8589934592);
        stats.SnapshotCount.Should().Be(12);
        stats.QuotaTotalBytes.Should().Be(16106127360);
        stats.QuotaUsedBytes.Should().Be(9663676416);
        stats.QuotaFreeBytes.Should().Be(6442450944);
        stats.QuotaTrashedBytes.Should().Be(104857600);
        var calls = await File.ReadAllTextAsync(Calls, Ct);
        calls.Should().Contain("restic -r rclone:bhgdrive:BackupHub/0193c6a4-0000-7000-8000-0000000000aa");
        calls.Should().Contain("--no-lock stats --mode raw-data");
        calls.Should().Contain("rclone about bhgdrive: --json --config /dev/null");
        calls.Split('\n').Where(l => l.StartsWith("restic ", StringComparison.Ordinal) || l.StartsWith("rclone ", StringComparison.Ordinal))
            .Should().AllSatisfy(l => l.Should().NotContain(JobSecretsTests.Password));
        calls.Should().Contain("RESTIC_PASSWORD", "the password goes to the environment");
    }

    [Fact]
    public async Task AFailedAbout_LeavesTheQuotaOut()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        Tools($"echo '{StatsLine}'; exit 0", "echo 'about not supported' >&2; exit 1");

        var response = await ProbeAsync();

        response.Status.Should().Be(ResponseStatus.Ok);
        response.RepositoryStats.StoredBytes.Should().Be(5368709120);
        response.RepositoryStats.HasQuotaTotalBytes.Should().BeFalse();
        response.RepositoryStats.HasQuotaFreeBytes.Should().BeFalse();
    }

    [Fact]
    public async Task ARepositoryNotCreatedYet_IsNotFound()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        Tools("exit 10", "exit 0");

        (await ProbeAsync()).Status.Should().Be(ResponseStatus.ErrorNotFound);
    }

    [Fact]
    public async Task AResticError_IsReported_WithoutSecret()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        Tools($"echo 'Fatal: wrong password {JobSecretsTests.Password}' >&2; exit 12", "exit 0");

        var response = await ProbeAsync();

        response.Status.Should().Be(ResponseStatus.ErrorInternal);
        response.Message.Should().Contain("Fatal").And.NotContain(JobSecretsTests.Password);
        response.ResultCase.Should().Be(CommandResponse.ResultOneofCase.None);
    }

    [Fact]
    public async Task RefusedSecrets_AreReported_AndNothingRuns()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        Tools("exit 0", "exit 0");

        var response = await ProbeAsync(new Secrets(new RpcException(new Status(StatusCode.PermissionDenied, "No."))));

        response.Status.Should().Be(ResponseStatus.ErrorInternal);
        response.Message.Should().Contain("PermissionDenied");
        File.Exists(Calls).Should().BeFalse();
    }

    [Theory]
    [InlineData("{\"total_size\":1}\n", true)]
    [InlineData("not json", false)]
    [InlineData("{\"total_size\":-1}", false)]
    public void TheStatsLine_IsParsedStrictly(string output, bool parsed)
    {
        RepositoryStatsProbe.TryParseStats(output, out _).Should().Be(parsed);
    }

    [Fact]
    public void TheRemoteRoot_IsTheRemoteName()
    {
        RepositoryStatsProbe.RemoteRoot("bhgdrive:BackupHub/x").Should().Be("bhgdrive:");
    }

    private sealed class Secrets(RpcException? error = null) : IJobSecretsClient
    {
        public Task<GetJobSecretsResponse> GetAsync(Guid jobId, Guid runId, CancellationToken cancellationToken) =>
            error is null ? Task.FromResult(JobSecretsTests.Valid()) : Task.FromException<GetJobSecretsResponse>(error);
    }
}
