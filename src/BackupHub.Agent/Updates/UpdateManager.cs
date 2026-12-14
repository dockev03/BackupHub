using BackupHub.Agent.Configuration;
using BackupHub.Agent.Enrollment;
using BackupHub.Agent.Ipc;
using BackupHub.Agent.Jobs;
using BackupHub.Contracts.V1;
using Grpc.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BackupHub.Agent.Updates;

/// <summary>What <see cref="UpdateManager.TryStart"/> answers at once.</summary>
public enum UpdateStart
{
    Started,

    /// <summary><c>updates.allowRemoteUpdate</c> is false.</summary>
    Disabled,

    /// <summary>No remote update on this platform (macOS, Linux without systemd).</summary>
    Unsupported,

    /// <summary>A run, a restore, a maintenance operation or another update is in progress.</summary>
    Busy,
}

/// <summary>Where the agent's command line said its configuration is: the guard reads the same file.</summary>
public sealed record AgentConfigPath(string Path);

/// <summary>
/// The agent's side of an update (10b-2, F41, S11, ADR-0011). It holds the run slot, downloads the package on the
/// channel of the command, checks it entirely (<see cref="UpdatePackageVerifier"/> and the file format), copies its own
/// executable as the guard, writes the journal and starts the guard, which installs, restarts the service and rolls
/// back if the new version does not connect in time. Once connected, the next agent commits the update
/// (<see cref="OnConnected"/>) and reports the final state.
/// </summary>
public sealed partial class UpdateManager(
    IOptions<AgentOptions> options,
    AgentConfigPath configPath,
    RunCoordinator runs,
    UpdateEventOutbox events,
    IUpdatePlatform? platform,
    UpdatePackageVerifier verifier,
    TimeProvider timeProvider,
    ILogger<UpdateManager> logger) : IHostedService
{
    /// <summary>A handed-over update whose guard never restarted the service frees the run slot after its delay and this margin.</summary>
    public static readonly TimeSpan HoldMargin = TimeSpan.FromMinutes(5);

    private readonly string _version = AgentInfoFactory.AgentVersion();
    private readonly UpdateJournal _journal = new(options.Value.DataDirectory);

    /// <summary>The executable of the running agent; replaceable for tests.</summary>
    public string? ExecutablePath { get; init; } = Environment.ProcessPath;

    /// <summary>The brand's service name, checked against the signed comment.</summary>
    public string Product { get; init; } = ServiceName.Current();

    /// <summary>The work of the update started last (tests).</summary>
    public Task Completion { get; private set; } = Task.CompletedTask;

    public UpdateStart TryStart(UpdateRequest request, IUpdatePackageSource source)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(source);
        var settings = options.Value.Updates;
        if (!settings.AllowRemoteUpdate)
        {
            LogDisabled(logger, request.UpdateId);
            return UpdateStart.Disabled;
        }

        if (platform is null || platform.Unsupported() is not null || ExecutablePath is null)
        {
            LogUnsupported(logger, request.UpdateId, platform?.Unsupported() ?? "unsupported_platform");
            return UpdateStart.Unsupported;
        }

        if (_journal.Read() is { Phase: UpdatePhase.Installing })
        {
            return UpdateStart.Busy;
        }

        var hold = runs.TryHold();
        if (hold is null)
        {
            return UpdateStart.Busy;
        }

        LogStarted(logger, request.UpdateId, request.Version);
        Completion = Task.Run(() => RunAsync(request, source, hold, settings.RollbackAfterMinutes, settings.AllowDowngrade), CancellationToken.None);
        return UpdateStart.Started;
    }

    /// <summary>
    /// After <c>Welcome</c>: the update this version came from is committed, and a final state not yet reported goes
    /// to the server.
    /// </summary>
    public void OnConnected()
    {
        var record = _journal.Read();
        if (record is null)
        {
            return;
        }

        if (record.Phase == UpdatePhase.Installing)
        {
            if (!string.Equals(record.ToVersion, _version, StringComparison.Ordinal))
            {
                // The previous version runs while its guard waits (MSI not applied yet, or rolling back): the guard decides.
                return;
            }

            record = record with { Phase = UpdatePhase.Committed, Reason = string.Empty, Reported = false };
            _journal.Write(record);
            LogCommitted(logger, record.UpdateId, _version);
        }

        if (record.Reported)
        {
            return;
        }

        events.Publish(Event(record.UpdateId, record.Phase == UpdatePhase.Committed ? UpdateState.Committed : UpdateState.RolledBack, record.Reason));
        _journal.Write(record with { Reported = true });
        if (record.Phase == UpdatePhase.Committed)
        {
            // The package and the copy of the previous version are no longer needed (the guard may still be running
            // from its copy under Windows: that file goes next time).
            _journal.DeleteWorkDirectory();
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // Leftovers of an update that ended (or never started): nothing waits on them.
        if (_journal.Read() is not { Phase: UpdatePhase.Installing })
        {
            _journal.DeleteWorkDirectory();
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private async Task RunAsync(UpdateRequest request, IUpdatePackageSource source, IDisposable hold, int rollbackAfterMinutes, bool allowDowngrade)
    {
        var handedOver = false;
        try
        {
            events.Publish(Event(request.UpdateId, UpdateState.Downloading, string.Empty));
            _journal.ResetWorkDirectory();
            var packagePath = Path.Combine(_journal.WorkDirectory, "package");
            var refusal = await DownloadAndCheckAsync(request, source, packagePath, allowDowngrade);
            if (refusal is not null)
            {
                LogRejected(logger, request.UpdateId, refusal);
                events.Publish(Event(request.UpdateId, refusal == "download_failed" ? UpdateState.Failed : UpdateState.Rejected, refusal));
                _journal.DeleteWorkDirectory();
                return;
            }

            // The guard is this very executable: known to work, it is also what a rollback puts back.
            var guardDirectory = Path.Combine(_journal.WorkDirectory, "guard");
            Identity.SecureFiles.CreateDirectory(guardDirectory);
            var guardPath = Path.Combine(guardDirectory, Path.GetFileName(ExecutablePath!));
            File.Copy(ExecutablePath!, guardPath, overwrite: true);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(guardPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            var record = new UpdateRecord(
                request.UpdateId,
                _version,
                request.Version,
                UpdatePhase.Installing,
                string.Empty,
                packagePath,
                ExecutablePath!,
                guardPath,
                Product,
                rollbackAfterMinutes,
                timeProvider.GetUtcNow(),
                Reported: false);
            _journal.Write(record);
            events.Publish(Event(request.UpdateId, UpdateState.Installing, string.Empty));
            try
            {
                await platform!.LaunchGuardAsync(record, configPath.Path, CancellationToken.None);
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException
                or System.ComponentModel.Win32Exception or Processes.ChildProcessStartException)
            {
                // Nothing was installed: the journal must not keep the agent busy.
                LogFailed(logger, request.UpdateId, e);
                _journal.Write(record with { Phase = UpdatePhase.RolledBack, Reason = "guard_failed", Reported = true });
                events.Publish(Event(request.UpdateId, UpdateState.Failed, "guard_failed"));
                _journal.DeleteWorkDirectory();
                return;
            }

            handedOver = true;
            LogHandedOver(logger, request.UpdateId, rollbackAfterMinutes);
            // The guard restarts the service; until then nothing else starts. Should it never do so, the slot frees up.
            _ = Task.Delay(TimeSpan.FromMinutes(rollbackAfterMinutes) + HoldMargin, timeProvider, CancellationToken.None)
                .ContinueWith(_ => hold.Dispose(), TaskScheduler.Default);
        }
#pragma warning disable CA1031 // An update always ends with an event; the details stay in the agent's log.
        catch (Exception e)
#pragma warning restore CA1031
        {
            LogFailed(logger, request.UpdateId, e);
            events.Publish(Event(request.UpdateId, UpdateState.Failed, "agent_error"));
            _journal.DeleteWorkDirectory();
        }
        finally
        {
            if (!handedOver)
            {
                hold.Dispose();
            }
        }
    }

    /// <returns>Null when the package may be installed; otherwise the stable reason code.</returns>
    private async Task<string?> DownloadAndCheckAsync(UpdateRequest request, IUpdatePackageSource source, string packagePath, bool allowDowngrade)
    {
        var file = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
        {
            file.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        await using var stream = new FileStream(packagePath, file);
        long received;
        try
        {
            received = await source.DownloadAsync(request.UpdateId, stream, request.SizeBytes, CancellationToken.None);
        }
        catch (UpdatePackageTooLargeException)
        {
            return "size_mismatch";
        }
        catch (RpcException e)
        {
            LogDownloadFailed(logger, request.UpdateId, e.StatusCode);
            return "download_failed";
        }

        if (received != request.SizeBytes)
        {
            return "size_mismatch";
        }

        await stream.FlushAsync();
        stream.Position = 0;
        var verification = await verifier.VerifyAsync(
            stream, request.Signature, request.Sha256, new UpdateExpectation(Product, platform!.Rid, _version, allowDowngrade), CancellationToken.None);
        if (!verification.Accepted)
        {
            return verification.ReasonCode;
        }

        if (!string.Equals(verification.Version, request.Version, StringComparison.Ordinal))
        {
            // The signed comment decides; a server announcing another version is wrong or lying.
            return "version_mismatch";
        }

        stream.Position = 0;
        var header = new byte[8];
        var read = await stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false);
        return platform.HasExpectedFormat(header.AsSpan(0, read)) ? null : "unexpected_format";
    }

    private UpdateEvent Event(Guid updateId, UpdateState state, string reason) => new()
    {
        UpdateId = updateId.ToString("D"),
        State = state,
        Version = _version,
        Reason = reason,
        TimestampUnixMs = timeProvider.GetUtcNow().ToUnixTimeMilliseconds(),
    };

    [LoggerMessage(Level = LogLevel.Information, Message = "Update {UpdateId} refused: updates.allowRemoteUpdate is false")]
    private static partial void LogDisabled(ILogger logger, Guid updateId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Update {UpdateId} refused: not supported here ({Reason})")]
    private static partial void LogUnsupported(ILogger logger, Guid updateId, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Update {UpdateId} to version {Version} started")]
    private static partial void LogStarted(ILogger logger, Guid updateId, string version);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Update {UpdateId} refused: {Reason}")]
    private static partial void LogRejected(ILogger logger, Guid updateId, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Download of update {UpdateId} failed: {Status}")]
    private static partial void LogDownloadFailed(ILogger logger, Guid updateId, StatusCode status);

    [LoggerMessage(Level = LogLevel.Information, Message = "Update {UpdateId} handed over to the guard; rollback unless the new version connects within {Minutes} min")]
    private static partial void LogHandedOver(ILogger logger, Guid updateId, int minutes);

    [LoggerMessage(Level = LogLevel.Information, Message = "Update {UpdateId} committed: version {Version} is connected")]
    private static partial void LogCommitted(ILogger logger, Guid updateId, string version);

    [LoggerMessage(Level = LogLevel.Error, Message = "Update {UpdateId} failed on the agent")]
    private static partial void LogFailed(ILogger logger, Guid updateId, Exception exception);
}
