using System.Security.Cryptography;
using System.Text;
using BackupHub.Agent.Jobs;
using BackupHub.Contracts.V1;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;

namespace BackupHub.Agent.Tests.Jobs;

/// <summary>
/// Phase 05, sub-step 05a-3: the encrypted local cache of the job secrets (ADR-0005, SECURITY.md S5). Sealed with
/// AES-256-GCM and an owner-only key on Linux, DPAPI (machine) on Windows; fed by each successful
/// <c>GetJobSecrets</c>, used only when the server cannot be reached, dropped with its job, a refusal or a revocation.
/// </summary>
public sealed class JobSecretCacheTests : IDisposable
{
    private static readonly Guid JobId = Guid.Parse("0193c6a4-0000-7000-8000-000000000011");
    private static readonly Guid OtherJobId = Guid.Parse("0193c6a4-0000-7000-8000-000000000012");
    private static readonly Guid RunId = Guid.Parse("0193c6a4-0000-7000-8000-000000000022");
    private static readonly string Revision = new('a', 32);

    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private readonly string _directory = Directory.CreateTempSubdirectory("bh-secrets-").FullName;
    private readonly ScheduleState _schedule = new();

    public JobSecretCacheTests() => Schedule(JobId, OtherJobId);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private void Schedule(params Guid[] jobIds)
    {
        var schedule = new SyncSchedule { Revision = Revision };
        schedule.Jobs.Add(jobIds.Select(id => new JobDefinition { JobId = id.ToString("D") }));
        _schedule.TryApply(schedule, out var error).Should().BeTrue(error);
    }

    private JobSecretCache Cache(ListLogger<JobSecretCache>? logger = null) =>
        new(_directory, ISecretSealer.ForThisMachine(_directory), _schedule, (Microsoft.Extensions.Logging.ILogger<JobSecretCache>?)logger ?? NullLogger<JobSecretCache>.Instance);

    private string CacheFile => Path.Combine(_directory, JobSecretCache.FileName);

    // The sealer.

    [Fact]
    public void ASealedSecret_OpensWithTheSameAssociatedData_Only()
    {
        var sealer = ISecretSealer.ForThisMachine(_directory);
        var secret = "restic-password"u8.ToArray();

        var sealedData = sealer.Seal(secret, "job-1"u8);

        sealedData.AsSpan().IndexOf(secret).Should().Be(-1, "the secret is not stored in clear");
        sealer.Open(sealedData, "job-1"u8).Should().Equal(secret);
        sealer.Invoking(s => s.Open(sealedData, "job-2"u8)).Should().Throw<CryptographicException>();
    }

    [Fact]
    public void AnAlteredBlob_DoesNotOpen()
    {
        var sealer = ISecretSealer.ForThisMachine(_directory);
        var sealedData = sealer.Seal("restic-password"u8, "job-1"u8);
        sealedData[^1] ^= 0x01;

        sealer.Invoking(s => s.Open(sealedData, "job-1"u8)).Should().Throw<CryptographicException>();
    }

    [Fact]
    public void TwoSeals_OfTheSameSecret_Differ()
    {
        var sealer = ISecretSealer.ForThisMachine(_directory);

        sealer.Seal("restic-password"u8, "job-1"u8).Should().NotEqual(sealer.Seal("restic-password"u8, "job-1"u8));
    }

    [Fact]
    public void OnLinux_TheKeyIs32RandomBytes_InAnOwnerOnlyFile_ReadBackByAnotherInstance()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows uses DPAPI (machine scope): no key file.");
            return;
        }

        var first = new AesGcmSecretSealer(_directory);
        var sealedData = first.Seal("restic-password"u8, "job-1"u8);

        new FileInfo(first.KeyPath).Length.Should().Be(AesGcmSecretSealer.KeySize);
        File.GetUnixFileMode(first.KeyPath).Should().Be(OwnerOnly);
        new AesGcmSecretSealer(_directory).Open(sealedData, "job-1"u8).Should().Equal("restic-password"u8.ToArray());
    }

    [Fact]
    public void OnWindows_TheSealerIsDpapi_WithNoKeyFile()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("DPAPI exists on Windows only.");
        }

        var sealer = ISecretSealer.ForThisMachine(_directory);

        sealer.GetType().Name.Should().Be(nameof(DpapiSecretSealer));
        sealer.Open(sealer.Seal("restic-password"u8, "job-1"u8), "job-1"u8).Should().Equal("restic-password"u8.ToArray());
        File.Exists(Path.Combine(_directory, AesGcmSecretSealer.KeyFileName)).Should().BeFalse();
    }

    // The cache.

    [Fact]
    public void StoredSecrets_AreReadBackByANewInstance_FromAnEncryptedOwnerOnlyFile()
    {
        using (var cache = Cache())
        {
            cache.Store(JobId, JobSecretsTests.Valid()).Should().BeTrue();
        }

        using var reopened = Cache();
        reopened.TryGet(JobId).Should().Be(JobSecretsTests.Valid());
        reopened.TryGet(OtherJobId).Should().BeNull();

        var bytes = File.ReadAllBytes(CacheFile);
        bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(JobSecretsTests.Password)).Should().Be(-1, "the password is never on disk in clear");
        bytes.AsSpan().IndexOf("bhgdrive"u8).Should().Be(-1, "nothing of the answer is on disk in clear");
        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(CacheFile).Should().Be(OwnerOnly);
        }
    }

    [Fact]
    public void AJobOutsideTheSchedule_IsNotCached()
    {
        using var cache = Cache();

        cache.Store(Guid.NewGuid(), JobSecretsTests.Valid()).Should().BeFalse("a manual run of an unscheduled job keeps nothing");
        cache.Jobs.Should().BeEmpty();
    }

    [Fact]
    public void AJobRemovedFromTheSchedule_LosesItsEntry_AtOnceAndOnDisk()
    {
        using var cache = Cache();
        cache.Store(JobId, JobSecretsTests.Valid());
        cache.Store(OtherJobId, JobSecretsTests.Valid());

        Schedule(OtherJobId);

        cache.Jobs.Should().Equal(OtherJobId);
        using var reopened = Cache();
        reopened.TryGet(JobId).Should().BeNull();
        reopened.TryGet(OtherJobId).Should().NotBeNull();
    }

    [Fact]
    public void AJobRemovedWhileTheAgentWasStopped_LosesItsEntry_AtStart()
    {
        using (var cache = Cache())
        {
            cache.Store(JobId, JobSecretsTests.Valid());
        }

        // The stored schedule read at start no longer has the job.
        Schedule(OtherJobId);
        using var reopened = Cache();

        reopened.Jobs.Should().BeEmpty();
        File.Exists(CacheFile).Should().BeFalse("no entry left: no file");
    }

    [Fact]
    public void AnEntryMovedToAnotherJob_DoesNotOpen_AndIsDropped()
    {
        using (var cache = Cache())
        {
            cache.Store(JobId, JobSecretsTests.Valid());
        }

        // Rewrite the job id of the entry (header: 4 magic bytes, version, count).
        var bytes = File.ReadAllBytes(CacheFile);
        OtherJobId.TryWriteBytes(bytes.AsSpan(9, 16)).Should().BeTrue();
        File.WriteAllBytes(CacheFile, bytes);

        var logger = new ListLogger<JobSecretCache>();
        using var reopened = Cache(logger);
        reopened.TryGet(OtherJobId).Should().BeNull();
        reopened.Jobs.Should().BeEmpty();
        logger.Messages.Should().Contain(m => m.Contains("cannot be opened", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { 1, 2, 3 })]
    [InlineData(new byte[] { 0x42, 0x48, 0x53, 0x43, 1, 5, 0, 0, 0 })]
    public void AnUnreadableFile_IsIgnored(byte[] content)
    {
        File.WriteAllBytes(CacheFile, content);
        var logger = new ListLogger<JobSecretCache>();

        using var cache = Cache(logger);

        cache.Jobs.Should().BeEmpty();
        logger.Messages.Should().Contain(m => m.Contains("unreadable", StringComparison.Ordinal));
        cache.Store(JobId, JobSecretsTests.Valid()).Should().BeTrue("the next answer of the server replaces it");
    }

    [Fact]
    public void Clear_RemovesTheFileAndTheKey()
    {
        using var cache = Cache();
        cache.Store(JobId, JobSecretsTests.Valid());

        cache.Clear();

        cache.TryGet(JobId).Should().BeNull();
        File.Exists(CacheFile).Should().BeFalse();
        File.Exists(Path.Combine(_directory, AesGcmSecretSealer.KeyFileName)).Should().BeFalse();
    }

    [Fact]
    public void NoLog_ContainsASecret()
    {
        var logger = new ListLogger<JobSecretCache>();
        using (var cache = Cache(logger))
        {
            cache.Store(JobId, JobSecretsTests.Valid());
            cache.TryGet(JobId);
            Schedule(OtherJobId);
        }

        logger.Messages.Should().NotContain(m => m.Contains(JobSecretsTests.Password, StringComparison.Ordinal));
    }

    // The client that feeds and uses the cache.

    private sealed class ScriptedClient(Func<GetJobSecretsResponse> answer) : IJobSecretsClient
    {
        public int Calls { get; private set; }

        public Task<GetJobSecretsResponse> GetAsync(Guid jobId, Guid runId, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(answer());
        }
    }

    private static Func<GetJobSecretsResponse> Throws(StatusCode code) => () => throw new RpcException(new Status(code, "test"));

    [Fact]
    public async Task ASuccessfulAnswer_IsReturned_AndCached()
    {
        using var cache = Cache();
        var client = new CachingJobSecretsClient(new ScriptedClient(JobSecretsTests.Valid), cache, NullLogger<CachingJobSecretsClient>.Instance);

        (await client.GetAsync(JobId, RunId, Ct)).Should().Be(JobSecretsTests.Valid());

        cache.TryGet(JobId).Should().Be(JobSecretsTests.Valid());
    }

    [Fact]
    public async Task AnInvalidAnswer_IsReturned_ButNotCached()
    {
        using var cache = Cache();
        var invalid = new GetJobSecretsResponse { ResticPassword = "x", Repository = "local:/etc" };
        var client = new CachingJobSecretsClient(new ScriptedClient(() => invalid), cache, NullLogger<CachingJobSecretsClient>.Instance);

        await client.GetAsync(JobId, RunId, Ct);

        cache.Jobs.Should().BeEmpty();
    }

    [Theory]
    [InlineData(StatusCode.Unavailable)]
    [InlineData(StatusCode.DeadlineExceeded)]
    public async Task AnUnreachableServer_GivesTheCachedSecrets(StatusCode code)
    {
        using var cache = Cache();
        cache.Store(JobId, JobSecretsTests.Valid());
        var logger = new ListLogger<CachingJobSecretsClient>();
        var client = new CachingJobSecretsClient(new ScriptedClient(Throws(code)), cache, logger);

        (await client.GetAsync(JobId, RunId, Ct)).Should().Be(JobSecretsTests.Valid());
        logger.Messages.Should().Contain(m => m.Contains("secrets from the local cache", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NoStreamAtAll_GivesTheCachedSecrets()
    {
        using var cache = Cache();
        cache.Store(JobId, JobSecretsTests.Valid());
        var client = new CachingJobSecretsClient(new CurrentJobSecretsClient(), cache, NullLogger<CachingJobSecretsClient>.Instance);

        (await client.GetAsync(JobId, RunId, Ct)).Should().Be(JobSecretsTests.Valid());
    }

    [Fact]
    public async Task AnUnreachableServer_WithoutCachedSecrets_StillFails()
    {
        using var cache = Cache();
        var client = new CachingJobSecretsClient(new ScriptedClient(Throws(StatusCode.Unavailable)), cache, NullLogger<CachingJobSecretsClient>.Instance);

        await client.Invoking(c => c.GetAsync(JobId, RunId, Ct)).Should().ThrowAsync<RpcException>()
            .Where(e => e.StatusCode == StatusCode.Unavailable);
    }

    [Theory]
    [InlineData(StatusCode.PermissionDenied)]
    [InlineData(StatusCode.FailedPrecondition)]
    public async Task ARefusal_IsReported_AndDropsTheCachedSecrets(StatusCode code)
    {
        using var cache = Cache();
        cache.Store(JobId, JobSecretsTests.Valid());
        var client = new CachingJobSecretsClient(new ScriptedClient(Throws(code)), cache, NullLogger<CachingJobSecretsClient>.Instance);

        await client.Invoking(c => c.GetAsync(JobId, RunId, Ct)).Should().ThrowAsync<RpcException>()
            .Where(e => e.StatusCode == code);
        cache.TryGet(JobId).Should().BeNull("the server's answer wins over the cache");
    }

    [Fact]
    public async Task AnyOtherError_IsReported_WithoutUsingTheCache()
    {
        using var cache = Cache();
        cache.Store(JobId, JobSecretsTests.Valid());
        var client = new CachingJobSecretsClient(new ScriptedClient(Throws(StatusCode.InvalidArgument)), cache, NullLogger<CachingJobSecretsClient>.Instance);

        await client.Invoking(c => c.GetAsync(JobId, RunId, Ct)).Should().ThrowAsync<RpcException>();
        cache.TryGet(JobId).Should().NotBeNull();
    }
}
