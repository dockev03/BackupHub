using System.Text.Json;
using BackupHub.Agent.Configuration;
using BackupHub.Agent.Destinations;
using BackupHub.Agent.Processes;
using BackupHub.Agent.Tools;
using BackupHub.Contracts.V1;
using Grpc.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BackupHub.Agent.Jobs;

/// <summary>
/// Answers <c>GetRepositoryStats</c> (F13): the size of a job's repository with <c>restic stats --mode raw-data</c>,
/// then the quota of its destination with <c>rclone about</c>. The secrets come from <c>GetJobSecrets</c>, like a run,
/// and go to the environment only (S5). Refused while a run is in progress (<c>ERROR_BUSY</c>): the server asks again
/// later. <c>--no-lock</c>: a run started meanwhile is never blocked by the statistics. A repository not created yet
/// answers <c>ERROR_NOT_FOUND</c>; a failed <c>rclone about</c> leaves the quota out.
/// </summary>
public sealed partial class RepositoryStatsProbe(
    IOptions<AgentOptions> options,
    ToolVersionDetector tools,
    RunCoordinator runs,
    ILogger<RepositoryStatsProbe> logger)
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(10);

    /// <summary>For each tool; shorter in tests.</summary>
    public TimeSpan Timeout { get; init; } = DefaultTimeout;

    public async Task GetAsync(CommandResponse response, Guid jobId, IJobSecretsClient secretsClient, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(secretsClient);
        if (runs.RunningRunId is not null)
        {
            Fail(response, ResponseStatus.ErrorBusy, "A run is in progress on this agent.");
            return;
        }

        var restic = tools.PathOf(AgentTool.Restic);
        var rclone = tools.PathOf(AgentTool.Rclone);
        if (!File.Exists(restic) || !File.Exists(rclone))
        {
            Fail(response, ResponseStatus.ErrorInternal, "restic or rclone is not installed next to the agent.");
            return;
        }

        JobSecrets? secrets;
        try
        {
            // Not a run: a fresh id stands for this request in the server's audit.
            secrets = JobSecrets.TryCreate(await secretsClient.GetAsync(jobId, Guid.CreateVersion7(), cancellationToken));
        }
        catch (RpcException e) when (!cancellationToken.IsCancellationRequested)
        {
            LogSecretsRefused(logger, jobId, e.StatusCode);
            Fail(response, ResponseStatus.ErrorInternal, $"The server did not hand over the job secrets ({e.StatusCode}).");
            return;
        }

        if (secrets is null)
        {
            Fail(response, ResponseStatus.ErrorInvalid, "The server sent a job configuration the agent does not accept.");
            return;
        }

        try
        {
            await ProbeAsync(response, jobId, secrets, restic, rclone, cancellationToken);
        }
        catch (ChildProcessStartException e)
        {
            LogToolFailedToStart(logger, e.InnerException?.Message ?? e.Message);
            Fail(response, ResponseStatus.ErrorInternal, "restic or rclone could not be started.");
        }
    }

    /// <summary><c>restic stats --json</c>: the stored size, the size before compression and the number of snapshots.</summary>
    public static bool TryParseStats(string output, out RepositoryStatsResult result)
    {
        ArgumentNullException.ThrowIfNull(output);
        result = new RepositoryStatsResult();
        foreach (var line in output.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith('{')).Reverse())
        {
            try
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                if (root.ValueKind == JsonValueKind.Object && Unsigned(root, "total_size") is { } stored)
                {
                    result.StoredBytes = stored;
                    result.UncompressedBytes = Unsigned(root, "total_uncompressed_size") ?? stored;
                    result.SnapshotCount = Unsigned(root, "snapshots_count") ?? 0;
                    return true;
                }
            }
            catch (JsonException)
            {
                // Not the summary line.
            }
        }

        return false;
    }

    /// <summary><c>rclone about --json</c>: each figure the backend reports; an absent one stays unset.</summary>
    public static bool TryParseQuota(string output, RepositoryStatsResult result)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(result);
        try
        {
            using var document = JsonDocument.Parse(output);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (Unsigned(root, "total") is { } total)
            {
                result.QuotaTotalBytes = total;
            }

            if (Unsigned(root, "used") is { } used)
            {
                result.QuotaUsedBytes = used;
            }

            if (Unsigned(root, "free") is { } free)
            {
                result.QuotaFreeBytes = free;
            }

            if (Unsigned(root, "trashed") is { } trashed)
            {
                result.QuotaTrashedBytes = trashed;
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>The root of the remote: <c>rclone about</c> reports the whole account, whatever the folder.</summary>
    public static string RemoteRoot(string remote)
    {
        ArgumentNullException.ThrowIfNull(remote);
        var colon = remote.IndexOf(':', StringComparison.Ordinal);
        return colon < 0 ? remote : remote[..(colon + 1)];
    }

    private async Task ProbeAsync(CommandResponse response, Guid jobId, JobSecrets secrets, string restic, string rclone, CancellationToken cancellationToken)
    {
        var dataDirectory = options.Value.DataDirectory;
        var environment = BackupExecutor.BuildEnvironment(secrets, dataDirectory);
        Directory.CreateDirectory(environment["TMPDIR"]);
        Directory.CreateDirectory(environment["RESTIC_CACHE_DIR"]);
        Directory.CreateDirectory(environment["RCLONE_CACHE_DIR"]);

        var stats = await ChildProcessRunner.RunAsync(
            new ChildProcessStart(restic, [.. BackupExecutor.GlobalArguments(secrets, rclone), "--no-lock", "stats", "--mode", "raw-data"], environment, Timeout),
            cancellationToken);
        if (!stats.TimedOut && stats.ExitCode == BackupExecutor.ExitRepositoryMissing)
        {
            Fail(response, ResponseStatus.ErrorNotFound, "The repository does not exist yet: no run created it.");
            return;
        }

        if (stats.TimedOut || stats.ExitCode != 0 || !TryParseStats(stats.StandardOutput, out var result))
        {
            LogToolFailed(logger, jobId, "restic stats", stats.TimedOut ? -1 : stats.ExitCode);
            Fail(response, ResponseStatus.ErrorInternal, stats.TimedOut
                ? $"restic stats did not finish within {Timeout.TotalMinutes:0} min."
                : BackupExecutor.Summarize(stats.StandardError, secrets) ?? $"restic stats failed with exit code {stats.ExitCode}.");
            return;
        }

        string[] aboutArguments =
        [
            "about", RemoteRoot(secrets.Rclone.Remote), "--json",
            "--config", OperatingSystem.IsWindows() ? "NUL" : "/dev/null",
            "--cache-dir", environment["RCLONE_CACHE_DIR"],
            "--retries", "1",
            "--low-level-retries", "1",
        ];
        var about = await ChildProcessRunner.RunAsync(
            new ChildProcessStart(rclone, aboutArguments, DestinationTester.BuildEnvironment(secrets.Rclone, environment["TMPDIR"]), Timeout),
            cancellationToken);
        if (about.TimedOut || about.ExitCode != 0 || !TryParseQuota(about.StandardOutput, result))
        {
            // The size is known: the quota stays unknown this time.
            LogToolFailed(logger, jobId, "rclone about", about.TimedOut ? -1 : about.ExitCode);
            result.ClearQuotaTotalBytes();
            result.ClearQuotaUsedBytes();
            result.ClearQuotaFreeBytes();
            result.ClearQuotaTrashedBytes();
        }

        response.Status = ResponseStatus.Ok;
        response.RepositoryStats = result;
        LogMeasured(logger, jobId, result.StoredBytes, result.SnapshotCount);
    }

    private static ulong? Unsigned(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetUInt64(out var number) ? number : null;

    private static void Fail(CommandResponse response, ResponseStatus status, string message)
    {
        response.ClearResult();
        response.Status = status;
        response.Message = message;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Statistics of job {JobId}: the server refused the secrets ({StatusCode})")]
    private static partial void LogSecretsRefused(ILogger logger, Guid jobId, StatusCode statusCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Statistics: a tool could not be started: {Reason}")]
    private static partial void LogToolFailedToStart(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Statistics of job {JobId}: {Command} failed (exit code {ExitCode}, -1 for a timeout)")]
    private static partial void LogToolFailed(ILogger logger, Guid jobId, string command, int exitCode);

    [LoggerMessage(Level = LogLevel.Information, Message = "Statistics of job {JobId}: {StoredBytes} bytes stored, {Snapshots} snapshots")]
    private static partial void LogMeasured(ILogger logger, Guid jobId, ulong storedBytes, ulong snapshots);
}
