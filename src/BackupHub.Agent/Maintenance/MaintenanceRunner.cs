using System.Diagnostics;
using System.Security.Cryptography;
using BackupHub.Agent.Browsing;
using BackupHub.Agent.Configuration;
using BackupHub.Agent.Jobs;
using BackupHub.Agent.Processes;
using BackupHub.Agent.Snapshots;
using BackupHub.Agent.Tools;
using BackupHub.Contracts.V1;
using Grpc.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BackupHub.Agent.Maintenance;

/// <summary>The end of a maintenance operation.</summary>
/// <param name="Succeeded">The operation ran (a check that found errors ran: <see cref="Integrity"/> says so).</param>
/// <param name="Message">Why it failed, or a warning on success; never a secret.</param>
public sealed record MaintenanceOutcome(bool Succeeded, string? Message, TimeSpan Duration)
{
    public IntegrityResult? Integrity { get; init; }

    public RestoreTestReport? RestoreTest { get; init; }

    public static MaintenanceOutcome Failed(string message) => new(false, message, TimeSpan.Zero);
}

/// <summary>
/// Runs the maintenance operations of 07b on the job's repository, in the agent's run slot (PROTOCOL.md, "Intégrité,
/// test de restauration et suppression"): the integrity check (F20), the restore test (F23) and the deletion of chosen
/// snapshots (F26). The secrets come from <c>GetJobSecrets</c> with the operation's id, like a run, and go to restic's
/// environment only (S5). Every restic argument is built here from checked ids and numbers (S4).
/// </summary>
public sealed partial class MaintenanceRunner(
    IOptions<AgentOptions> options,
    ToolVersionDetector tools,
    PathGuard guard,
    TimeProvider timeProvider,
    ILogger<MaintenanceRunner> logger)
{
    /// <summary>The restore test's private folder, under the agent's data directory.</summary>
    public const string VerifyFolderName = "verify";

    public const int MaxMessageLength = BackupExecutor.MaxMessageLength;

    /// <summary>Unix rights of the restore test's folders: the agent's account only.</summary>
    public const UnixFileMode PrivateDirectoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>For the listings (snapshots); the check, the restore and the prune have no limit but cancellation.</summary>
    public TimeSpan ListTimeout { get; init; } = SnapshotReader.DefaultTimeout;

    /// <summary>On cancellation, how long restic has after <c>SIGINT</c> before it is killed.</summary>
    public TimeSpan StopGracePeriod { get; init; } = BackupExecutor.DefaultStopGracePeriod;

    /// <summary>Draws the sample; a seeded one in tests.</summary>
    public Random Random { get; init; } = Random.Shared;

    /// <summary>Where the restore tests write: <c>&lt;dataDirectory&gt;/verify</c>.</summary>
    public string VerifyRoot => Path.Combine(options.Value.DataDirectory, VerifyFolderName);

    /// <summary>
    /// <c>restic check</c> (F20). Exit code 0: healthy; errors reported by restic (exit code 1 with a summary that
    /// counts them, or "repository contains errors"): damaged, still a success of the check. Anything else: failed.
    /// </summary>
    public async Task<MaintenanceOutcome> CheckAsync(IntegrityCheckRequest request, IJobSecretsClient secretsClient, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (restic, refusal) = await PrepareAsync(request.JobId, request.CheckId, secretsClient, cancellationToken);
        if (restic is null)
        {
            return MaintenanceOutcome.Failed(refusal);
        }

        LogChecking(logger, request.CheckId, request.JobId, request.ReadDataPercent);
        var started = Stopwatch.GetTimestamp();
        var result = await restic.RunAsync(MaintenanceCommands.CheckArguments(request.ReadDataPercent), Timeout.InfiniteTimeSpan, StopGracePeriod, null, cancellationToken);
        var duration = Stopwatch.GetElapsedTime(started);
        if (result is null)
        {
            return MaintenanceOutcome.Failed("restic could not be started.");
        }

        var output = MaintenanceCommands.ParseCheck(result.StandardOutput);
        var errors = MaintenanceCommands.ErrorMessages(restic.Secrets.Mask(result.StandardError));
        var reportedErrors = errors.Any(e => e.Contains("repository contains errors", StringComparison.OrdinalIgnoreCase));
        if (result.ExitCode == 0 || (result.ExitCode == 1 && (output.ErrorCount > 0 || output.BrokenPacks.Count > 0 || reportedErrors)))
        {
            var damaged = result.ExitCode != 0 || output.ErrorCount > 0 || output.BrokenPacks.Count > 0;
            var integrity = new IntegrityResult
            {
                Damaged = damaged,
                ErrorCount = (uint)Math.Min(output.ErrorCount, uint.MaxValue),
                ReadDataPercent = (uint)request.ReadDataPercent,
            };
            integrity.BrokenPacks.AddRange(output.BrokenPacks);
            if (damaged)
            {
                integrity.Errors.AddRange(errors);
            }

            LogChecked(logger, request.CheckId, damaged, output.ErrorCount);
            return new MaintenanceOutcome(true, null, duration) { Integrity = integrity };
        }

        LogToolFailed(logger, request.CheckId, "check", result.ExitCode);
        return new MaintenanceOutcome(false, Failure("restic check", result, restic.Secrets), duration);
    }

    /// <summary>
    /// The restore test (F23): the newest snapshot of each kind of the job, a random sample of their files, restored
    /// with <c>restic restore --verify</c> into a new private folder, each file compared with its source when the source
    /// has not changed, then the folder deleted whatever happens (cancellation included).
    /// </summary>
    public async Task<MaintenanceOutcome> VerifyAsync(RestoreTestRequest request, IJobSecretsClient secretsClient, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (restic, refusal) = await PrepareAsync(request.JobId, request.TestId, secretsClient, cancellationToken);
        if (restic is null)
        {
            return MaintenanceOutcome.Failed(refusal);
        }

        var started = Stopwatch.GetTimestamp();
        var latest = await restic.RunAsync(MaintenanceCommands.LatestSnapshotsArguments(request.JobId), ListTimeout, null, null, cancellationToken, keepLongOutput: true);
        if (latest is null || latest.TimedOut || latest.ExitCode != 0)
        {
            return latest?.ExitCode == BackupExecutor.ExitRepositoryMissing
                ? MaintenanceOutcome.Failed("The repository does not exist yet: no run created it.")
                : MaintenanceOutcome.Failed(Failure("restic snapshots", latest, restic.Secrets));
        }

        var snapshots = MaintenanceCommands.ParseLatestSnapshots(latest.StandardOutput, request.JobId);
        if (snapshots.Count == 0)
        {
            return MaintenanceOutcome.Failed("The job has no snapshot yet: nothing to test.");
        }

        // Reservoir sampling over every regular file of the snapshots: memory bounded by the sample.
        var sample = new List<SnapshotFile>(request.SampleSize);
        long candidates = 0;
        foreach (var snapshot in snapshots)
        {
            var listing = await restic.RunAsync(
                MaintenanceCommands.LsAllArguments(snapshot.Id),
                Timeout.InfiniteTimeSpan,
                StopGracePeriod,
                line =>
                {
                    if (MaintenanceCommands.ParseFile(snapshot.Id, line) is not { } file)
                    {
                        return;
                    }

                    candidates++;
                    if (sample.Count < request.SampleSize)
                    {
                        sample.Add(file);
                    }
                    else if (Random.NextInt64(candidates) is var slot && slot < request.SampleSize)
                    {
                        sample[(int)slot] = file;
                    }
                },
                cancellationToken);
            if (listing is null || listing.ExitCode != 0)
            {
                return MaintenanceOutcome.Failed(Failure("restic ls", listing, restic.Secrets));
            }
        }

        if (sample.Count == 0)
        {
            return MaintenanceOutcome.Failed("The job's snapshots hold no file the test can restore.");
        }

        LogTesting(logger, request.TestId, request.JobId, sample.Count, candidates);
        var root = Path.Combine(VerifyRoot, request.TestId.ToString("N"));
        var report = new RestoreTestReport { SnapshotId = snapshots[0].Id, CandidateFiles = (ulong)candidates };
        string? warning = null;
        try
        {
            CreatePrivate(VerifyRoot);
            if (Directory.Exists(root))
            {
                return MaintenanceOutcome.Failed("The test folder already exists: nothing was restored.");
            }

            CreatePrivate(root);
            foreach (var group in sample.GroupBy(f => f.SnapshotId, StringComparer.Ordinal))
            {
                var target = Path.Combine(root, group.Key[..8]);
                var restore = await restic.RunAsync(
                    MaintenanceCommands.VerifyRestoreArguments(group.Key, group.Select(f => f.Path).Distinct(StringComparer.Ordinal), target),
                    Timeout.InfiniteTimeSpan,
                    StopGracePeriod,
                    null,
                    cancellationToken);
                if (restore is null || restore.ExitCode != 0)
                {
                    // The files of this snapshot that were not written show as missing; the test goes on.
                    warning ??= Failure("restic restore --verify", restore, restic.Secrets);
                }

                foreach (var file in group)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    report.Files.Add(new RestoreTestFile
                    {
                        SnapshotId = file.SnapshotId,
                        Path = file.Path,
                        Size = (ulong)file.Size,
                        Result = await JudgeAsync(file, MaintenanceCommands.RestoredPath(target, file.Path), cancellationToken),
                    });
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            LogTestFolderFailed(logger, request.TestId, e.GetType().Name);
            return MaintenanceOutcome.Failed("The test folder could not be written under the agent's data directory.");
        }
        finally
        {
            report.TemporaryFilesLeft = !TemporaryTree.TryDelete(root);
            if (report.TemporaryFilesLeft)
            {
                LogTestFolderLeft(logger, request.TestId);
            }
        }

        var duration = Stopwatch.GetElapsedTime(started);
        var good = report.Files.Count(f => f.Result is RestoreTestResult.Identical or RestoreTestResult.Verified);
        LogTested(logger, request.TestId, good, report.Files.Count);
        return new MaintenanceOutcome(true, warning, duration) { RestoreTest = report };
    }

    /// <summary>
    /// The deletion of chosen snapshots (F26): each one must exist, carry the job's tag and be at least
    /// <see cref="SnapshotDeletionRequest.MinimumAgeDays"/> old (S15), otherwise nothing is deleted. Then
    /// <c>restic forget</c> of those ids and <c>restic prune</c>; a failed prune only warns.
    /// </summary>
    public async Task<MaintenanceOutcome> ForgetAsync(SnapshotDeletionRequest request, IJobSecretsClient secretsClient, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (restic, refusal) = await PrepareAsync(request.JobId, request.DeletionId, secretsClient, cancellationToken);
        if (restic is null)
        {
            return MaintenanceOutcome.Failed(refusal);
        }

        var started = Stopwatch.GetTimestamp();
        var listing = await restic.RunAsync(SnapshotCommands.SnapshotsByIdArguments([.. request.SnapshotIds]), ListTimeout, null, null, cancellationToken, keepLongOutput: true);
        if (listing is null || listing.TimedOut)
        {
            return MaintenanceOutcome.Failed(Failure("restic snapshots", listing, restic.Secrets));
        }

        if (listing.ExitCode == BackupExecutor.ExitRepositoryMissing)
        {
            return MaintenanceOutcome.Failed("The repository does not exist yet: nothing was deleted.");
        }

        var found = listing.ExitCode == 0 ? SnapshotCommands.ParseSnapshots(listing.StandardOutput, filter: null)?.Snapshots.ToDictionary(s => s.Id, StringComparer.Ordinal) : null;
        var jobTag = BackupExecutor.JobTag(request.JobId);
        var oldest = timeProvider.GetUtcNow().AddDays(-request.MinimumAgeDays).ToUnixTimeMilliseconds();
        foreach (var id in request.SnapshotIds)
        {
            if (found is null || !found.TryGetValue(id, out var snapshot) || !snapshot.Tags.Contains(jobTag))
            {
                return MaintenanceOutcome.Failed("A snapshot to delete does not exist or is not this job's: nothing was deleted.");
            }

            if (snapshot.TimeUnixMs > oldest)
            {
                return MaintenanceOutcome.Failed($"A snapshot to delete is younger than {request.MinimumAgeDays} days (deletion protection): nothing was deleted.");
            }
        }

        LogDeleting(logger, request.DeletionId, request.JobId, request.SnapshotIds.Count);
        var forget = await restic.RunAsync(MaintenanceCommands.ForgetArguments(request.SnapshotIds), BackupExecutor.DefaultRepositoryTimeout, StopGracePeriod, null, cancellationToken);
        if (forget is null || forget.TimedOut || forget.ExitCode != 0)
        {
            LogToolFailed(logger, request.DeletionId, "forget", forget?.ExitCode ?? -1);
            return new MaintenanceOutcome(false, Failure("restic forget", forget, restic.Secrets), Stopwatch.GetElapsedTime(started));
        }

        var prune = await restic.RunAsync(MaintenanceCommands.PruneArguments(), Timeout.InfiniteTimeSpan, StopGracePeriod, null, cancellationToken);
        string? warning = null;
        if (prune is null || prune.ExitCode != 0)
        {
            LogToolFailed(logger, request.DeletionId, "prune", prune?.ExitCode ?? -1);
            warning = Bound($"Snapshots deleted, but the prune failed: {Failure("restic prune", prune, restic.Secrets)} The next prune frees the space.");
        }

        LogDeleted(logger, request.DeletionId, request.SnapshotIds.Count);
        return new MaintenanceOutcome(true, warning, Stopwatch.GetElapsedTime(started));
    }

    /// <summary>Deletes what a killed agent left of a restore test (called at start, before any operation).</summary>
    public void PurgeLeftovers()
    {
        if (!Directory.Exists(VerifyRoot))
        {
            return;
        }

        foreach (var directory in Directory.EnumerateDirectories(VerifyRoot))
        {
            if (!TemporaryTree.TryDelete(directory))
            {
                LogLeftoverKept(logger, Path.GetFileName(directory));
            }
        }
    }

    /// <summary>
    /// How one restored file went: missing (absent, or another size), identical or different when its source is a file
    /// of the agent's roots (PathGuard, S4) with the same size and modification time as in the snapshot, verified otherwise.
    /// </summary>
    private async Task<RestoreTestResult> JudgeAsync(SnapshotFile file, string restored, CancellationToken cancellationToken)
    {
        var restoredInfo = new FileInfo(restored);
        if (!restoredInfo.Exists || restoredInfo.Length != file.Size)
        {
            return RestoreTestResult.Missing;
        }

        string? source = null;
        try
        {
            if (MaintenanceCommands.NativePath(file.Path, OperatingSystem.IsWindows()) is { } native)
            {
                source = guard.ResolveSource(native);
            }
        }
        catch (BrowsingException)
        {
            // Outside the roots, excluded or gone: restic's verification is the only check.
        }

        var sourceInfo = source is null ? null : new FileInfo(source);
        if (sourceInfo is not { Exists: true } || sourceInfo.Length != file.Size
            || (sourceInfo.LastWriteTimeUtc - file.Modified.UtcDateTime).Duration() > TimeSpan.FromMicroseconds(1))
        {
            return RestoreTestResult.Verified;
        }

        try
        {
            var expected = await HashAsync(sourceInfo.FullName, cancellationToken);
            var actual = await HashAsync(restored, cancellationToken);
            return expected.AsSpan().SequenceEqual(actual) ? RestoreTestResult.Identical : RestoreTestResult.Different;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return RestoreTestResult.Verified;
        }
    }

    private static async Task<byte[]> HashAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, useAsync: true);
        return await SHA256.HashDataAsync(stream, cancellationToken);
    }

    private static void CreatePrivate(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(directory);
        }
        else
        {
            Directory.CreateDirectory(directory, PrivateDirectoryMode);
        }
    }

    /// <summary>Tools present and recent enough, then the job's secrets: a restic ready to run, or null and why.</summary>
    private async Task<(ResticRunner? Restic, string Refusal)> PrepareAsync(Guid jobId, Guid operationId, IJobSecretsClient secretsClient, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(secretsClient);
        var restic = tools.PathOf(AgentTool.Restic);
        var rclone = tools.PathOf(AgentTool.Rclone);
        if (!File.Exists(restic) || !File.Exists(rclone))
        {
            return (null, "restic or rclone is not installed next to the agent.");
        }

        if (ResticRequirement.Refusal(tools.LastResticVersion) is { } tooOld)
        {
            return (null, tooOld);
        }

        JobSecrets? secrets;
        try
        {
            secrets = JobSecrets.TryCreate(await secretsClient.GetAsync(jobId, operationId, cancellationToken));
        }
        catch (RpcException e) when (!cancellationToken.IsCancellationRequested)
        {
            LogSecretsRefused(logger, operationId, e.StatusCode);
            return (null, e.StatusCode == StatusCode.Unavailable
                ? "The server is unreachable: the job secrets are not available."
                : $"The server did not hand over the job secrets ({e.StatusCode}).");
        }

        if (secrets is null)
        {
            return (null, "The server sent a job configuration the agent does not accept.");
        }

        var environment = BackupExecutor.BuildEnvironment(secrets, options.Value.DataDirectory);
        Directory.CreateDirectory(environment["TMPDIR"]);
        Directory.CreateDirectory(environment["RESTIC_CACHE_DIR"]);
        Directory.CreateDirectory(environment["RCLONE_CACHE_DIR"]);
        return (new ResticRunner(restic, BackupExecutor.GlobalArguments(secrets, rclone), environment, secrets), string.Empty);
    }

    private static string Failure(string command, ChildProcessResult? result, JobSecrets secrets)
    {
        if (result is null)
        {
            return $"{command} could not be started.";
        }

        if (result.TimedOut)
        {
            return $"{command} did not finish in time.";
        }

        var reason = result.ExitCode switch
        {
            BackupExecutor.ExitRepositoryMissing => "the repository does not exist",
            BackupExecutor.ExitLockFailed => "the repository is locked by another operation",
            BackupExecutor.ExitWrongPassword => "wrong repository password",
            _ => MaintenanceCommands.ErrorMessages(secrets.Mask(result.StandardError)).LastOrDefault(),
        };
        return Bound($"{command} failed{(reason is null ? "." : $": {reason}.")}");
    }

    private static string Bound(string message) =>
        message.Length <= MaxMessageLength ? message : message[..(MaxMessageLength - 1)] + "…";

    /// <summary>One restic with its global arguments and closed environment; null results when it cannot start.</summary>
    private sealed record ResticRunner(string Path, List<string> Global, Dictionary<string, string> Environment, JobSecrets Secrets)
    {
        public async Task<ChildProcessResult?> RunAsync(
            IReadOnlyList<string> arguments,
            TimeSpan timeout,
            TimeSpan? gracefulStop,
            Action<string>? onLine,
            CancellationToken cancellationToken,
            bool keepLongOutput = false)
        {
            try
            {
                return await ChildProcessRunner.RunAsync(
                    new ChildProcessStart(
                        Path,
                        [.. Global, .. arguments],
                        Environment,
                        timeout,
                        onLine,
                        GracefulStop: gracefulStop,
                        KeptOutputLength: keepLongOutput ? SnapshotReader.KeptSnapshotsOutput : null),
                    cancellationToken);
            }
            catch (ChildProcessStartException)
            {
                return null;
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Maintenance operation {OperationId}: the server refused the job secrets ({Status})")]
    private static partial void LogSecretsRefused(ILogger logger, Guid operationId, StatusCode status);

    [LoggerMessage(Level = LogLevel.Information, Message = "Integrity check {CheckId} of the repository of job {JobId} started ({Percent} % of the data read)")]
    private static partial void LogChecking(ILogger logger, Guid checkId, Guid jobId, int percent);

    [LoggerMessage(Level = LogLevel.Information, Message = "Integrity check {CheckId} done: damaged {Damaged}, {Errors} errors")]
    private static partial void LogChecked(ILogger logger, Guid checkId, bool damaged, long errors);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Maintenance operation {OperationId}: restic {Command} failed with exit code {ExitCode}")]
    private static partial void LogToolFailed(ILogger logger, Guid operationId, string command, int exitCode);

    [LoggerMessage(Level = LogLevel.Information, Message = "Restore test {TestId} of job {JobId}: {Sample} files drawn among {Candidates}")]
    private static partial void LogTesting(ILogger logger, Guid testId, Guid jobId, int sample, long candidates);

    [LoggerMessage(Level = LogLevel.Information, Message = "Restore test {TestId} done: {Good} of {Total} files restored correctly")]
    private static partial void LogTested(ILogger logger, Guid testId, int good, int total);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Restore test {TestId}: the test folder could not be written ({Error})")]
    private static partial void LogTestFolderFailed(ILogger logger, Guid testId, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Restore test {TestId}: the test folder could not be deleted entirely")]
    private static partial void LogTestFolderLeft(ILogger logger, Guid testId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A restore test folder left by a previous run could not be deleted: {Name}")]
    private static partial void LogLeftoverKept(ILogger logger, string name);

    [LoggerMessage(Level = LogLevel.Information, Message = "Deletion {DeletionId} of {Count} snapshots of job {JobId} started")]
    private static partial void LogDeleting(ILogger logger, Guid deletionId, Guid jobId, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Deletion {DeletionId} done ({Count} snapshots)")]
    private static partial void LogDeleted(ILogger logger, Guid deletionId, int count);
}
