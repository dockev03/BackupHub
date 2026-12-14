using Microsoft.Extensions.Logging;

namespace BackupHub.Agent.Updates;

/// <summary>
/// The <c>update-guard</c> command (10b-2), run from the copy of the previous executable, outside the service: it
/// installs the package, restarts the service, then waits for the new version to commit the update (it does so once
/// connected to the server). Without a commit in <c>updates.rollbackAfterMinutes</c>, or when the installation fails,
/// it puts the previous executable back and restarts the service: a version that does not start, crashes or cannot
/// reach the server is rolled back as well.
/// </summary>
public sealed partial class UpdateGuard(UpdateJournal journal, IUpdatePlatform platform, TimeProvider timeProvider, ILogger<UpdateGuard> logger)
{
    /// <summary>How often the journal is read while waiting for the commit.</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(5);

    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        if (journal.Read() is not { Phase: UpdatePhase.Installing } record)
        {
            LogNothingToDo(logger);
            return 0;
        }

        LogInstalling(logger, record.UpdateId, record.FromVersion, record.ToVersion);
        bool installed;
        try
        {
            installed = await platform.InstallAsync(record, cancellationToken);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            LogInstallError(logger, record.UpdateId, e);
            installed = false;
        }

        if (!installed)
        {
            return await RollBackAsync(record, "install_failed", cancellationToken);
        }

        var deadline = timeProvider.GetUtcNow().AddMinutes(record.RollbackAfterMinutes);
        while (timeProvider.GetUtcNow() < deadline)
        {
            await Task.Delay(PollInterval, timeProvider, cancellationToken);
            if (journal.Read() is { Phase: not UpdatePhase.Installing } current && current.UpdateId == record.UpdateId)
            {
                LogSettled(logger, record.UpdateId, current.Phase);
                return 0;
            }
        }

        // Read once more: the new version may have committed during the last delay.
        if (journal.Read() is { Phase: UpdatePhase.Committed } committed && committed.UpdateId == record.UpdateId)
        {
            return 0;
        }

        return await RollBackAsync(record, "no_reconnection", cancellationToken);
    }

    private async Task<int> RollBackAsync(UpdateRecord record, string reason, CancellationToken cancellationToken)
    {
        // Written first: the previous version, once restarted, reads it and reports the rollback.
        journal.Write(record with { Phase = UpdatePhase.RolledBack, Reason = reason, Reported = false });
        LogRollingBack(logger, record.UpdateId, reason, record.FromVersion);
        try
        {
            await platform.RollbackAsync(record, cancellationToken);
            return 0;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            LogRollbackFailed(logger, record.UpdateId, e);
            journal.Write(record with { Phase = UpdatePhase.RolledBack, Reason = "rollback_failed", Reported = false });
            return 1;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "No update to install")]
    private static partial void LogNothingToDo(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Installing update {UpdateId}: {FromVersion} to {ToVersion}")]
    private static partial void LogInstalling(ILogger logger, Guid updateId, string fromVersion, string toVersion);

    [LoggerMessage(Level = LogLevel.Error, Message = "Installation of update {UpdateId} failed")]
    private static partial void LogInstallError(ILogger logger, Guid updateId, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Update {UpdateId} settled: {Phase}")]
    private static partial void LogSettled(ILogger logger, Guid updateId, UpdatePhase phase);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Update {UpdateId}: rolling back ({Reason}) to version {Version}")]
    private static partial void LogRollingBack(ILogger logger, Guid updateId, string reason, string version);

    [LoggerMessage(Level = LogLevel.Critical, Message = "Rollback of update {UpdateId} failed: restore the previous version by hand")]
    private static partial void LogRollbackFailed(ILogger logger, Guid updateId, Exception exception);
}
