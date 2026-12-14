using BackupHub.Agent.Databases;
using BackupHub.Agent.Destinations;
using BackupHub.Agent.Docker;
using BackupHub.Agent.Jobs;
using BackupHub.Agent.Restores;
using BackupHub.Agent.Snapshots;
using BackupHub.Contracts.V1;
using Microsoft.Extensions.Logging;

namespace BackupHub.Agent.Browsing;

/// <summary>
/// Answers the requests the server sends on the <c>Connect</c> stream. The set is closed (SECURITY.md S4): anything
/// but <c>ListDirectory</c>, <c>TestDestination</c>, <c>GetRepositoryStats</c>, <c>DiscoverDocker</c>, <c>RunJobNow</c>, <c>RestoreDatabase</c>,
/// <c>RestoreFiles</c> (07a-2), <c>CancelRun</c>, <c>SyncSchedule</c> and the snapshot readings (<c>ListSnapshots</c>, <c>ListSnapshotDirectory</c>,
/// <c>DiffSnapshots</c>, 07a-1) and the maintenance operations (<c>CheckRepository</c>, <c>VerifyRestore</c>,
/// <c>ForgetSnapshots</c>, 07b) and <c>UpdateAgent</c> (10b-2) gets <c>ERROR_UNSUPPORTED</c>. <c>DiscoverDocker</c> is refused with
/// <c>ERROR_DISABLED</c> before anything runs unless the Docker integration is enabled locally (S10).
/// A few requests run at once; beyond, <c>ERROR_BUSY</c>. Runs are handed to <see cref="RunCoordinator"/> and answered
/// at once: they take none of these slots.
/// </summary>
public sealed partial class CommandDispatcher(
    DirectoryLister lister,
    DestinationTester tester,
    RunCoordinator runs,
    ScheduleState schedule,
    RepositoryStatsProbe stats,
    DockerDiscoverer docker,
    ILogger<CommandDispatcher> logger,
    DatabaseRestorer? restorer = null,
    SnapshotReader? snapshots = null,
    FileRestorer? fileRestorer = null,
    Maintenance.MaintenanceRunner? maintenance = null,
    Updates.UpdateManager? updates = null) : IDisposable
{
    public const int MaxConcurrentCommands = 4;

    public const int MaxCorrelationIdLength = 64;

    private readonly SemaphoreSlim _slots = new(MaxConcurrentCommands, MaxConcurrentCommands);

    /// <param name="secrets">Fetches a destination's secrets on the channel of the stream the message came from.</param>
    /// <param name="jobSecrets">Fetches a job's secrets on that same channel, for a run started here.</param>
    /// <returns>The response to send, or null when the message calls for none (<c>Welcome</c>, no correlation id).</returns>
    public Task<CommandResponse?> HandleAsync(ServerMessage message, IDestinationSecretsClient secrets, IJobSecretsClient jobSecrets, CancellationToken cancellationToken) =>
        HandleAsync(message, secrets, jobSecrets, restoreSecrets: null, cancellationToken);

    /// <param name="restoreSecrets">Fetches a restore's secrets on that same channel (06b); null: restores are refused.</param>
    public Task<CommandResponse?> HandleAsync(
        ServerMessage message,
        IDestinationSecretsClient secrets,
        IJobSecretsClient jobSecrets,
        IRestoreSecretsClient? restoreSecrets,
        CancellationToken cancellationToken) =>
        HandleAsync(message, secrets, jobSecrets, restoreSecrets, packages: null, cancellationToken);

    /// <param name="packages">Downloads an update's package on that same channel (10b-2); null: updates are refused.</param>
    public async Task<CommandResponse?> HandleAsync(
        ServerMessage message,
        IDestinationSecretsClient secrets,
        IJobSecretsClient jobSecrets,
        IRestoreSecretsClient? restoreSecrets,
        Updates.IUpdatePackageSource? packages,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.PayloadCase == ServerMessage.PayloadOneofCase.Welcome)
        {
            return null;
        }

        if (string.IsNullOrEmpty(message.CorrelationId) || message.CorrelationId.Length > MaxCorrelationIdLength)
        {
            LogNoCorrelation(logger, message.PayloadCase);
            return null;
        }

        var response = new CommandResponse { CorrelationId = message.CorrelationId };
        switch (message.PayloadCase)
        {
            case ServerMessage.PayloadOneofCase.RunJobNow:
                return StartRun(response, message.RunJobNow, jobSecrets);
            case ServerMessage.PayloadOneofCase.CancelRun:
                return CancelRun(response, message.CancelRun);
            case ServerMessage.PayloadOneofCase.SyncSchedule:
                return SyncSchedule(response, message.SyncSchedule);
            case ServerMessage.PayloadOneofCase.RestoreDatabase:
                return StartRestore(response, message.RestoreDatabase, restoreSecrets);
            case ServerMessage.PayloadOneofCase.RestoreFiles:
                return StartFileRestore(response, message.RestoreFiles, restoreSecrets);
            case ServerMessage.PayloadOneofCase.CheckRepository:
            case ServerMessage.PayloadOneofCase.VerifyRestore:
            case ServerMessage.PayloadOneofCase.ForgetSnapshots:
                return StartMaintenance(response, message, jobSecrets);
            case ServerMessage.PayloadOneofCase.UpdateAgent:
                return StartUpdate(response, message.UpdateAgent, packages);
            case ServerMessage.PayloadOneofCase.DiscoverDocker when !docker.Enabled:
                LogDockerDisabled(logger);
                return Fail(response, ResponseStatus.ErrorDisabled, "The Docker integration is disabled in the agent's configuration.");
        }

        if (message.PayloadCase is not (ServerMessage.PayloadOneofCase.ListDirectory or ServerMessage.PayloadOneofCase.TestDestination
            or ServerMessage.PayloadOneofCase.GetRepositoryStats or ServerMessage.PayloadOneofCase.DiscoverDocker
            or ServerMessage.PayloadOneofCase.ListSnapshots or ServerMessage.PayloadOneofCase.ListSnapshotDirectory
            or ServerMessage.PayloadOneofCase.DiffSnapshots))
        {
            // An unknown oneof case reads as None: the server speaks a newer protocol, or something is wrong.
            LogUnsupported(logger, message.PayloadCase);
            return Fail(response, ResponseStatus.ErrorUnsupported, "Unknown command.");
        }

        if (!await _slots.WaitAsync(0, cancellationToken))
        {
            return Fail(response, ResponseStatus.ErrorBusy, "Too many requests in progress.");
        }

        try
        {
            if (message.PayloadCase == ServerMessage.PayloadOneofCase.TestDestination)
            {
                // Only a GUID: it goes back to the server as is, never to rclone.
                if (!Guid.TryParseExact(message.TestDestination.DestinationId, "D", out var destinationId))
                {
                    return Fail(response, ResponseStatus.ErrorInvalid, "Invalid destination id.");
                }

                await tester.TestAsync(response, destinationId, secrets, cancellationToken);
                return response;
            }

            if (message.PayloadCase == ServerMessage.PayloadOneofCase.GetRepositoryStats)
            {
                if (!Guid.TryParseExact(message.GetRepositoryStats.JobId, "D", out var jobId))
                {
                    return Fail(response, ResponseStatus.ErrorInvalid, "Invalid job id.");
                }

                await stats.GetAsync(response, jobId, jobSecrets, cancellationToken);
                return response;
            }

            if (message.PayloadCase is ServerMessage.PayloadOneofCase.ListSnapshots or ServerMessage.PayloadOneofCase.ListSnapshotDirectory
                or ServerMessage.PayloadOneofCase.DiffSnapshots)
            {
                await ReadSnapshotsAsync(response, message, jobSecrets, cancellationToken);
                return response;
            }

            if (message.PayloadCase == ServerMessage.PayloadOneofCase.DiscoverDocker)
            {
                await docker.DiscoverAsync(response, cancellationToken);
                return response;
            }

            var request = message.ListDirectory;
            response.Directory = await Task.Run(() => lister.List(request.Path, request.PageSize, request.PageToken, cancellationToken), cancellationToken);
            response.Status = ResponseStatus.Ok;
            LogListed(logger, response.Directory.Entries.Count);
        }
        catch (BrowsingException e)
        {
            LogRefused(logger, e.Status);
            Fail(response, e.Status, e.Message);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // The agent answers whatever happens; the details stay in its own log.
        catch (Exception e)
#pragma warning restore CA1031
        {
            LogFailed(logger, message.PayloadCase, e);
            Fail(response, ResponseStatus.ErrorInternal, "The command failed on the agent.");
        }
        finally
        {
            _slots.Release();
        }

        return response;
    }

    public void Dispose() => _slots.Dispose();

    /// <summary>Read-only restic commands (07a-1): they take a slot, never the run slot, and run during a backup.</summary>
    private Task ReadSnapshotsAsync(CommandResponse response, ServerMessage message, IJobSecretsClient jobSecrets, CancellationToken cancellationToken)
    {
        if (snapshots is null)
        {
            Fail(response, ResponseStatus.ErrorUnsupported, "Snapshots cannot be read on this agent.");
            return Task.CompletedTask;
        }

        return message.PayloadCase switch
        {
            ServerMessage.PayloadOneofCase.ListSnapshots => snapshots.ListAsync(response, message.ListSnapshots, jobSecrets, cancellationToken),
            ServerMessage.PayloadOneofCase.ListSnapshotDirectory => snapshots.ListDirectoryAsync(response, message.ListSnapshotDirectory, jobSecrets, cancellationToken),
            _ => snapshots.DiffAsync(response, message.DiffSnapshots, jobSecrets, cancellationToken),
        };
    }

    /// <summary>
    /// Only what the agent needs to refuse at once; the sources and exclusions are checked by the executor, links
    /// resolved, and a refusal there ends the run with FAILED.
    /// </summary>
    private CommandResponse StartRun(CommandResponse response, RunJobNow request, IJobSecretsClient jobSecrets)
    {
        ArgumentNullException.ThrowIfNull(jobSecrets);
        if (request.Job is not { } job || !Guid.TryParseExact(job.JobId, "D", out var jobId))
        {
            return Fail(response, ResponseStatus.ErrorInvalid, "Invalid job definition.");
        }

        if (!job.Enabled)
        {
            return Fail(response, ResponseStatus.ErrorDisabled, "The job is disabled.");
        }

        if (runs.TryStart(jobId, job, RunTrigger.Manual, jobSecrets) is not { } runId)
        {
            LogRunRefused(logger, jobId);
            return Fail(response, ResponseStatus.ErrorBusy, "A run is already in progress on this agent.");
        }

        response.Status = ResponseStatus.Ok;
        response.RunAccepted = new RunAccepted { RunId = runId.ToString("D") };
        return response;
    }

    /// <summary>
    /// A database restore (06b) takes the run slot. The request is checked here (forms only: a refusal costs nothing);
    /// what the local configuration allows is checked by the restorer, and a refusal there ends with FAILED, before
    /// any secret is asked.
    /// </summary>
    private CommandResponse StartRestore(CommandResponse response, RestoreDatabase message, IRestoreSecretsClient? restoreSecrets)
    {
        if (restorer is null || restoreSecrets is null)
        {
            return Fail(response, ResponseStatus.ErrorUnsupported, "Database restores are not available on this agent.");
        }

        if (DatabaseRestoreRequest.TryCreate(message, out var error) is not { } request)
        {
            LogRestoreInvalid(logger, error);
            return Fail(response, ResponseStatus.ErrorInvalid, error);
        }

        if (!runs.TryStartRestore(request.RestoreId, request.JobId, cancellation => restorer.RunAsync(request, restoreSecrets, cancellation)))
        {
            LogRestoreRefused(logger, request.RestoreId);
            return Fail(response, ResponseStatus.ErrorBusy, "A run or a restore is already in progress on this agent.");
        }

        response.Status = ResponseStatus.Ok;
        response.RunAccepted = new RunAccepted { RunId = request.RestoreId.ToString("D") };
        return response;
    }

    /// <summary>
    /// A file restore (07a-2) takes the run slot. The request is checked here (forms only), and refused with
    /// <c>ERROR_DISABLED</c> when the agent has no local <c>restoreDirectory</c>; the folder is named now by the agent.
    /// </summary>
    private CommandResponse StartFileRestore(CommandResponse response, RestoreFiles message, IRestoreSecretsClient? restoreSecrets)
    {
        if (fileRestorer is null || restoreSecrets is null)
        {
            return Fail(response, ResponseStatus.ErrorUnsupported, "File restores are not available on this agent.");
        }

        if (FileRestoreCommands.TryCreate(message, out var error) is not { } request)
        {
            LogRestoreInvalid(logger, error);
            return Fail(response, ResponseStatus.ErrorInvalid, error);
        }

        if (fileRestorer.PlanDirectory(request) is not { } directory)
        {
            LogFileRestoreDisabled(logger, request.RestoreId);
            return Fail(response, ResponseStatus.ErrorDisabled, "Restores are disabled on this agent: set restoreDirectory in agent.json.");
        }

        if (!runs.TryStartFileRestore(request.RestoreId, request.JobId, directory, cancellation => fileRestorer.RunAsync(request, directory, restoreSecrets, cancellation)))
        {
            LogRestoreRefused(logger, request.RestoreId);
            return Fail(response, ResponseStatus.ErrorBusy, "A run or a restore is already in progress on this agent.");
        }

        response.Status = ResponseStatus.Ok;
        response.RunAccepted = new RunAccepted { RunId = request.RestoreId.ToString("D") };
        return response;
    }

    /// <summary>
    /// A maintenance operation (07b) takes the run slot. The request is checked here (ids and numbers only); the
    /// operation fetches the job secrets itself and ends with FAILED when anything else is wrong.
    /// </summary>
    private CommandResponse StartMaintenance(CommandResponse response, ServerMessage message, IJobSecretsClient jobSecrets)
    {
        ArgumentNullException.ThrowIfNull(jobSecrets);
        if (maintenance is null)
        {
            return Fail(response, ResponseStatus.ErrorUnsupported, "Maintenance operations are not available on this agent.");
        }

        Guid operationId;
        Guid jobId;
        RunTrigger trigger;
        Func<CancellationToken, Task<Func<DateTimeOffset, JobEvent>>> operation;
        string error;
        switch (message.PayloadCase)
        {
            case ServerMessage.PayloadOneofCase.CheckRepository when Maintenance.MaintenanceCommands.TryCreate(message.CheckRepository, out error) is { } check:
                (operationId, jobId, trigger) = (check.CheckId, check.JobId, RunTrigger.IntegrityCheck);
                operation = async cancellation =>
                {
                    var outcome = await maintenance.CheckAsync(check, jobSecrets, cancellation);
                    return at => JobEvents.MaintenanceFinished(check.CheckId, check.JobId, RunTrigger.IntegrityCheck, at, outcome, e => e.Integrity = outcome.Integrity);
                };
                break;
            case ServerMessage.PayloadOneofCase.VerifyRestore when Maintenance.MaintenanceCommands.TryCreate(message.VerifyRestore, out error) is { } test:
                (operationId, jobId, trigger) = (test.TestId, test.JobId, RunTrigger.RestoreTest);
                operation = async cancellation =>
                {
                    var outcome = await maintenance.VerifyAsync(test, jobSecrets, cancellation);
                    return at => JobEvents.MaintenanceFinished(test.TestId, test.JobId, RunTrigger.RestoreTest, at, outcome, e => e.RestoreTest = outcome.RestoreTest);
                };
                break;
            case ServerMessage.PayloadOneofCase.ForgetSnapshots when Maintenance.MaintenanceCommands.TryCreate(message.ForgetSnapshots, out error) is { } deletion:
                (operationId, jobId, trigger) = (deletion.DeletionId, deletion.JobId, RunTrigger.SnapshotDeletion);
                operation = async cancellation =>
                {
                    var outcome = await maintenance.ForgetAsync(deletion, jobSecrets, cancellation);
                    return at => JobEvents.MaintenanceFinished(deletion.DeletionId, deletion.JobId, RunTrigger.SnapshotDeletion, at, outcome);
                };
                break;
            default:
                LogMaintenanceInvalid(logger, message.PayloadCase);
                return Fail(response, ResponseStatus.ErrorInvalid, "Invalid maintenance request.");
        }

        if (!runs.TryStartMaintenance(operationId, jobId, trigger, operation))
        {
            LogRestoreRefused(logger, operationId);
            return Fail(response, ResponseStatus.ErrorBusy, "A run or another operation is already in progress on this agent.");
        }

        response.Status = ResponseStatus.Ok;
        response.RunAccepted = new RunAccepted { RunId = operationId.ToString("D") };
        return response;
    }

    /// <summary>
    /// An update (10b-2) holds the run slot: answered with <c>Ack</c> once started, then by <c>UpdateEvent</c> messages.
    /// Refused at once when the local configuration does not allow it (<c>ERROR_DISABLED</c>), when the platform has no
    /// remote update (<c>ERROR_UNSUPPORTED</c>) or while anything else is in progress (<c>ERROR_BUSY</c>).
    /// </summary>
    private CommandResponse StartUpdate(CommandResponse response, UpdateAgent message, Updates.IUpdatePackageSource? packages)
    {
        if (updates is null || packages is null)
        {
            return Fail(response, ResponseStatus.ErrorUnsupported, "Updates are not available on this agent.");
        }

        if (Updates.UpdateRequest.TryCreate(message, out var error) is not { } request)
        {
            LogRestoreInvalid(logger, error);
            return Fail(response, ResponseStatus.ErrorInvalid, error);
        }

        switch (updates.TryStart(request, packages))
        {
            case Updates.UpdateStart.Disabled:
                return Fail(response, ResponseStatus.ErrorDisabled, "Remote updates are disabled on this agent: set updates.allowRemoteUpdate in agent.json.");
            case Updates.UpdateStart.Unsupported:
                return Fail(response, ResponseStatus.ErrorUnsupported, "Remote updates are not supported on this machine.");
            case Updates.UpdateStart.Busy:
                return Fail(response, ResponseStatus.ErrorBusy, "A run, an operation or an update is in progress on this agent.");
        }

        response.Status = ResponseStatus.Ok;
        response.Ack = new Ack();
        return response;
    }

    private CommandResponse CancelRun(CommandResponse response, CancelRun request)
    {
        if (!Guid.TryParseExact(request.RunId, "D", out var runId))
        {
            return Fail(response, ResponseStatus.ErrorInvalid, "Invalid run id.");
        }

        if (!runs.TryCancel(runId))
        {
            return Fail(response, ResponseStatus.ErrorNotFound, "No such run in progress.");
        }

        response.Status = ResponseStatus.Ok;
        response.Ack = new Ack();
        return response;
    }

    private CommandResponse SyncSchedule(CommandResponse response, SyncSchedule request)
    {
        if (!schedule.TryApply(request, out var error))
        {
            LogScheduleRefused(logger, error);
            return Fail(response, ResponseStatus.ErrorInvalid, error);
        }

        LogScheduleReceived(logger, request.Revision, request.Jobs.Count);
        response.Status = ResponseStatus.Ok;
        response.Ack = new Ack();
        return response;
    }

    private static CommandResponse Fail(CommandResponse response, ResponseStatus status, string message)
    {
        response.ClearResult();
        response.Status = status;
        response.Message = message;
        return response;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Server message {Payload} without a valid correlation id ignored")]
    private static partial void LogNoCorrelation(ILogger logger, ServerMessage.PayloadOneofCase payload);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Unsupported server command {Payload} refused")]
    private static partial void LogUnsupported(ILogger logger, ServerMessage.PayloadOneofCase payload);

    [LoggerMessage(Level = LogLevel.Information, Message = "Docker discovery refused: the Docker integration is disabled locally")]
    private static partial void LogDockerDisabled(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Run of job {JobId} refused: a run is already in progress")]
    private static partial void LogRunRefused(ILogger logger, Guid jobId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Restore request refused: {Reason}")]
    private static partial void LogRestoreInvalid(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Maintenance request {Payload} refused: invalid ids or numbers")]
    private static partial void LogMaintenanceInvalid(ILogger logger, ServerMessage.PayloadOneofCase payload);

    [LoggerMessage(Level = LogLevel.Information, Message = "Restore {RestoreId} refused: a run or a restore is already in progress")]
    private static partial void LogRestoreRefused(ILogger logger, Guid restoreId);

    [LoggerMessage(Level = LogLevel.Information, Message = "File restore {RestoreId} refused: restoreDirectory is not set in agent.json")]
    private static partial void LogFileRestoreDisabled(ILogger logger, Guid restoreId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Schedule revision {Revision} received ({Jobs} jobs)")]
    private static partial void LogScheduleReceived(ILogger logger, string revision, int jobs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Schedule refused: {Reason}")]
    private static partial void LogScheduleRefused(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Directory listed ({Entries} entries)")]
    private static partial void LogListed(ILogger logger, int entries);

    [LoggerMessage(Level = LogLevel.Information, Message = "Directory listing refused: {Status}")]
    private static partial void LogRefused(ILogger logger, ResponseStatus status);

    [LoggerMessage(Level = LogLevel.Error, Message = "Command {Payload} failed")]
    private static partial void LogFailed(ILogger logger, ServerMessage.PayloadOneofCase payload, Exception exception);
}
