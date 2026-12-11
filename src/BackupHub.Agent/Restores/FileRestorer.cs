using System.Diagnostics;
using BackupHub.Agent.Configuration;
using BackupHub.Agent.Jobs;
using BackupHub.Agent.Processes;
using BackupHub.Agent.Snapshots;
using BackupHub.Agent.Tools;
using Grpc.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BackupHub.Agent.Restores;

/// <summary>The end of a file restore.</summary>
/// <param name="Message">Why it failed; never a secret.</param>
/// <param name="Entries">Files and folders written.</param>
/// <param name="Bytes">Bytes written.</param>
public sealed record FileRestoreOutcome(bool Succeeded, string? Message, long Entries, long Bytes, TimeSpan Duration)
{
    public static FileRestoreOutcome Failed(string message) => new(false, message, 0, 0, TimeSpan.Zero);
}

/// <summary>
/// Restores files of a snapshot (07a-2, F21, F25; PROTOCOL.md, "Restauration de fichiers"): into a folder the agent
/// creates itself under its local <c>restoreDirectory</c> (<see cref="FileRestoreCommands.TargetDirectory"/>), never
/// in place and never over an existing folder (SECURITY.md S4). The secrets of the source repository come from
/// <c>GetRestoreSecrets</c> once, are kept in memory for this restore only and never written to the agent's cache: the
/// target agent may be another agent than the job's (F25). The snapshot must carry the job's tag.
/// </summary>
public sealed partial class FileRestorer(
    IOptions<AgentOptions> options,
    ToolVersionDetector tools,
    TimeProvider timeProvider,
    ILogger<FileRestorer> logger)
{
    /// <summary>Longest message sent back to the server.</summary>
    public const int MaxMessageLength = BackupExecutor.MaxMessageLength;

    /// <summary>Unix rights of the restore folder: only the agent's account (root) enters it, whatever was restored inside (setuid files included).</summary>
    public const UnixFileMode PrivateDirectoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>For the check of the snapshot; the restore itself has no time limit, only cancellation stops it.</summary>
    public TimeSpan CheckTimeout { get; init; } = SnapshotReader.DefaultTimeout;

    /// <summary>On cancellation, how long restic has after <c>SIGINT</c> before it is killed.</summary>
    public TimeSpan StopGracePeriod { get; init; } = BackupExecutor.DefaultStopGracePeriod;

    /// <summary>
    /// The folder of this restore, named now; null when the agent has no <c>restoreDirectory</c> (restores disabled).
    /// Creates nothing.
    /// </summary>
    public string? PlanDirectory(FileRestoreRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return options.Value.RestoreDirectory is { Length: > 0 } root
            ? FileRestoreCommands.TargetDirectory(root, timeProvider.GetUtcNow(), request.RestoreId)
            : null;
    }

    /// <exception cref="OperationCanceledException">Cancelled: restic was stopped; what it wrote stays in the folder.</exception>
    public async Task<FileRestoreOutcome> RunAsync(FileRestoreRequest request, string targetDirectory, IRestoreSecretsClient secretsClient, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(targetDirectory);
        ArgumentNullException.ThrowIfNull(secretsClient);

        // Before any secret is fetched: a refusal costs nothing and reveals nothing.
        if (options.Value.RestoreDirectory is not { Length: > 0 } root
            || !string.Equals(Path.GetDirectoryName(targetDirectory), Path.TrimEndingDirectorySeparator(root), StringComparison.Ordinal))
        {
            return FileRestoreOutcome.Failed("Restores are disabled on this agent: set restoreDirectory in agent.json.");
        }

        if (Directory.Exists(targetDirectory) || File.Exists(targetDirectory))
        {
            return FileRestoreOutcome.Failed("The restore folder already exists: nothing was restored.");
        }

        var restic = tools.PathOf(AgentTool.Restic);
        var rclone = tools.PathOf(AgentTool.Rclone);
        if (!File.Exists(restic) || !File.Exists(rclone))
        {
            return FileRestoreOutcome.Failed("restic or rclone is not installed next to the agent.");
        }

        if (ResticRequirement.Refusal(tools.LastResticVersion) is { } tooOld)
        {
            return FileRestoreOutcome.Failed(tooOld);
        }

        JobSecrets? secrets;
        try
        {
            secrets = JobSecrets.TryCreate(await secretsClient.GetAsync(request.RestoreId, cancellationToken));
        }
        catch (RpcException e) when (!cancellationToken.IsCancellationRequested)
        {
            LogSecretsRefused(logger, request.RestoreId, e.StatusCode);
            return FileRestoreOutcome.Failed(e.StatusCode == StatusCode.Unavailable
                ? "The server is unreachable: the restore secrets are not available."
                : $"The server did not hand over the restore secrets ({e.StatusCode}).");
        }

        // A file restore needs the repository only: no database password may come with it.
        if (secrets is null || secrets.DatabasePasswords.Count > 0)
        {
            return FileRestoreOutcome.Failed("The server sent a restore configuration the agent does not accept.");
        }

        var environment = BackupExecutor.BuildEnvironment(secrets, options.Value.DataDirectory);
        Directory.CreateDirectory(environment["TMPDIR"]);
        Directory.CreateDirectory(environment["RESTIC_CACHE_DIR"]);
        Directory.CreateDirectory(environment["RCLONE_CACHE_DIR"]);
        var global = BackupExecutor.GlobalArguments(secrets, rclone);

        // restic restore knows no tag filter for an id: the snapshot is checked first, as for a comparison (07a-1).
        if (await CheckSnapshotAsync(request, restic, global, environment, secrets, cancellationToken) is { } refusal)
        {
            return FileRestoreOutcome.Failed(refusal);
        }

        if (CreateTarget(root, targetDirectory) is { } notCreated)
        {
            return FileRestoreOutcome.Failed(notCreated);
        }

        LogRestoring(logger, request.RestoreId, request.JobId, request.Paths.Count);
        FileRestoreSummary? summary = null;
        var started = Stopwatch.GetTimestamp();
        ChildProcessResult result;
        try
        {
            result = await ChildProcessRunner.RunAsync(
                new ChildProcessStart(
                    restic,
                    [.. global, .. FileRestoreCommands.RestoreArguments(request, targetDirectory)],
                    environment,
                    Timeout.InfiniteTimeSpan,
                    line => summary = FileRestoreCommands.ParseSummary(line) ?? summary,
                    GracefulStop: StopGracePeriod),
                cancellationToken);
        }
        catch (ChildProcessStartException)
        {
            return FileRestoreOutcome.Failed("restic could not be started.");
        }

        var duration = Stopwatch.GetElapsedTime(started);
        if (result.ExitCode != 0)
        {
            LogFailed(logger, request.RestoreId, result.ExitCode);
            var detail = FileRestoreCommands.LastError(secrets.Mask(result.StandardError));
            return new FileRestoreOutcome(
                false,
                Bound($"restic restore failed{(detail is null ? "." : $": {Clean(detail)}")} What was written stays in {targetDirectory}."),
                summary?.Entries ?? 0,
                summary?.Bytes ?? 0,
                duration);
        }

        if (request.Paths.Count > 0 && summary is not { Entries: > 0 })
        {
            // Nothing matched: the empty folder goes, rather than a success that restored nothing.
            TryDeleteEmpty(targetDirectory);
            return FileRestoreOutcome.Failed("None of the selected paths is in the snapshot: nothing was restored.");
        }

        LogRestored(logger, request.RestoreId, summary?.Entries ?? 0, summary?.Bytes ?? 0);
        return new FileRestoreOutcome(true, null, summary?.Entries ?? 0, summary?.Bytes ?? 0, duration);
    }

    /// <returns>Null when the snapshot exists and carries the job's tag; why it cannot be restored otherwise.</returns>
    private async Task<string?> CheckSnapshotAsync(
        FileRestoreRequest request,
        string restic,
        List<string> global,
        Dictionary<string, string> environment,
        JobSecrets secrets,
        CancellationToken cancellationToken)
    {
        ChildProcessResult result;
        try
        {
            result = await ChildProcessRunner.RunAsync(
                new ChildProcessStart(
                    restic,
                    [.. global, .. SnapshotCommands.SnapshotsByIdArguments(request.SnapshotId)],
                    environment,
                    CheckTimeout,
                    KeptOutputLength: SnapshotReader.KeptSnapshotsOutput),
                cancellationToken);
        }
        catch (ChildProcessStartException)
        {
            return "restic could not be started.";
        }

        if (result.TimedOut)
        {
            return $"restic snapshots did not finish within {CheckTimeout.TotalMinutes:0.#} min.";
        }

        if (result.ExitCode == BackupExecutor.ExitRepositoryMissing)
        {
            return "The repository does not exist yet: no run created it.";
        }

        if (result.ExitCode != 0 && SnapshotCommands.IsSnapshotMissing(result.StandardError))
        {
            return "No such snapshot for this job.";
        }

        if (result.ExitCode != 0)
        {
            var detail = FileRestoreCommands.LastError(secrets.Mask(result.StandardError));
            return Bound($"restic snapshots failed{(detail is null ? "." : $": {Clean(detail)}")}");
        }

        var jobTag = BackupExecutor.JobTag(request.JobId);
        var snapshots = SnapshotCommands.ParseSnapshots(result.StandardOutput, filter: null)?.Snapshots ?? [];
        var matching = snapshots.Where(s => s.Id.StartsWith(request.SnapshotId, StringComparison.Ordinal)).ToList();
        if (matching.Count > 1)
        {
            return "This short snapshot id matches several snapshots.";
        }

        return matching.Count == 1 && matching[0].Tags.Contains(jobTag) ? null : "No such snapshot for this job.";
    }

    /// <summary>
    /// Creates <paramref name="root"/> when it is missing, then the restore folder, which must not exist: private to the
    /// agent's account on Linux and macOS. Null once created.
    /// </summary>
    private string? CreateTarget(string root, string targetDirectory)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(root);
                if (Directory.Exists(targetDirectory))
                {
                    return "The restore folder already exists: nothing was restored.";
                }

                Directory.CreateDirectory(targetDirectory);
            }
            else
            {
                Directory.CreateDirectory(root, PrivateDirectoryMode);
                if (Directory.Exists(targetDirectory) || File.Exists(targetDirectory))
                {
                    return "The restore folder already exists: nothing was restored.";
                }

                Directory.CreateDirectory(targetDirectory, PrivateDirectoryMode);
            }

            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            LogNotCreated(logger, e.GetType().Name);
            return "The restore folder could not be created under restoreDirectory.";
        }
    }

    private static void TryDeleteEmpty(string directory)
    {
        try
        {
            if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
            {
                Directory.Delete(directory);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // An empty folder left behind is harmless.
        }
    }

    private static string Clean(string text) => new([.. text.Select(c => char.IsControl(c) ? ' ' : c)]);

    private static string Bound(string message) =>
        message.Length <= MaxMessageLength ? message : message[..(MaxMessageLength - 1)] + "…";

    [LoggerMessage(Level = LogLevel.Warning, Message = "File restore {RestoreId}: the server refused the secrets ({Status})")]
    private static partial void LogSecretsRefused(ILogger logger, Guid restoreId, StatusCode status);

    [LoggerMessage(Level = LogLevel.Information, Message = "File restore {RestoreId} from the repository of job {JobId} started ({PathCount} paths, 0 = all)")]
    private static partial void LogRestoring(ILogger logger, Guid restoreId, Guid jobId, int pathCount);

    [LoggerMessage(Level = LogLevel.Warning, Message = "File restore {RestoreId}: restic failed with exit code {ExitCode}")]
    private static partial void LogFailed(ILogger logger, Guid restoreId, int exitCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The restore folder could not be created ({Error})")]
    private static partial void LogNotCreated(ILogger logger, string error);

    [LoggerMessage(Level = LogLevel.Information, Message = "File restore {RestoreId} done ({Entries} entries, {Bytes} bytes)")]
    private static partial void LogRestored(ILogger logger, Guid restoreId, long entries, long bytes);
}
