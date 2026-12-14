using BackupHub.Agent.Configuration;
using BackupHub.Agent.Jobs;
using BackupHub.Contracts.V1;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BackupHub.Agent.Ipc;

/// <summary>
/// Answers the requests of the tray client (docs/WINDOWS-CLIENT.md). The set of requests is closed and none of them
/// changes the configuration, reads a secret, browses files or stops the agent: a client can start a backup of a job the
/// server scheduled here, stop the backup in progress, and read. A backup started here is reported to the server with the
/// <c>LOCAL_TRAY</c> trigger, which audits it.
/// </summary>
public sealed partial class IpcRequestHandler(
    IOptions<AgentOptions> options,
    ScheduleState schedule,
    IRunStarter runs,
    IBackupCanceller canceller,
    IJobSecretsClient secrets,
    IpcStatusProvider status,
    ILogger<IpcRequestHandler> logger)
{
    /// <summary>Refuses a request that is malformed or that this caller may not make; null when it may go on.</summary>
    public IpcResponse? Check(IpcRequest request, CallerIdentity caller)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(caller);
        if (request.V != IpcProtocol.Version)
        {
            return IpcResponse.Failure(IpcErrors.UnsupportedVersion);
        }

        if (!IpcRequestKinds.All.Contains(request.Type, StringComparer.Ordinal))
        {
            return IpcResponse.Failure(IpcErrors.UnknownRequest);
        }

        if (!IpcAuthorization.IsAllowed(request.Type, caller.Level, options.Value.Tray.AllowRunNow))
        {
            LogRefused(logger, request.Type, caller.Name);
            return IpcResponse.Failure(IpcErrors.Forbidden);
        }

        return null;
    }

    /// <summary>
    /// Runs a request that has one answer. <c>SubscribeEvents</c> is not one: the server streams it after
    /// <see cref="Check"/>.
    /// </summary>
    public IpcResponse Handle(IpcRequest request, CallerIdentity caller)
    {
        if (Check(request, caller) is { } refused)
        {
            return refused;
        }

        return request.Type switch
        {
            IpcRequestKinds.GetStatus => new IpcResponse { Ok = true, Status = status.GetStatus() },
            IpcRequestKinds.RunJobNow => RunJobNow(request.JobId, caller),
            IpcRequestKinds.CancelRun => CancelRun(caller),
            IpcRequestKinds.GetLogPath => GetLogPath(),
            _ => IpcResponse.Failure(IpcErrors.UnknownRequest),
        };
    }

    private IpcResponse RunJobNow(string? jobIdText, CallerIdentity caller)
    {
        if (!Guid.TryParseExact(jobIdText, "D", out var jobId))
        {
            return IpcResponse.Failure(IpcErrors.InvalidRequest);
        }

        // The definition is the one the server scheduled here: the tray names a job, it never describes one. A job the
        // server disabled is not in a position to run.
        var job = schedule.Jobs.FirstOrDefault(j => j.Enabled && string.Equals(j.JobId, jobId.ToString("D"), StringComparison.OrdinalIgnoreCase));
        if (job is null)
        {
            return IpcResponse.Failure(IpcErrors.NotFound);
        }

        if (runs.TryStart(jobId, job, RunTrigger.LocalTray, secrets) is not { } runId)
        {
            return IpcResponse.Failure(IpcErrors.Busy);
        }

        LogRunStarted(logger, jobId, runId, caller.Name);
        return new IpcResponse { Ok = true, RunId = runId };
    }

    private IpcResponse CancelRun(CallerIdentity caller)
    {
        if (canceller.TryCancelBackup() is not { } runId)
        {
            return IpcResponse.Failure(IpcErrors.NotRunning);
        }

        LogRunCancelled(logger, runId, caller.Name);
        return new IpcResponse { Ok = true, RunId = runId };
    }

    private IpcResponse GetLogPath() =>
        options.Value.Tray.LogPath is { } path
            ? new IpcResponse { Ok = true, LogPath = path }
            : IpcResponse.Failure(IpcErrors.NotAvailable);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Local request {Request} refused for {Account}")]
    private static partial void LogRefused(ILogger logger, string request, string account);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {JobId}: run {RunId} started from the tray by {Account}")]
    private static partial void LogRunStarted(ILogger logger, Guid jobId, Guid runId, string account);

    [LoggerMessage(Level = LogLevel.Information, Message = "Run {RunId} stopped from the tray by {Account}")]
    private static partial void LogRunCancelled(ILogger logger, Guid runId, string account);
}
