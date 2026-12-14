using BackupHub.Agent.Ipc;

namespace BackupHub.Tray.State;

/// <summary>What the icon says (docs/WINDOWS-CLIENT.md): green, blue, red, orange, grey.</summary>
public enum TrayState
{
    /// <summary>Connected, nothing failed.</summary>
    Ok,

    /// <summary>A backup is in progress (animated).</summary>
    Running,

    /// <summary>The last backup of a job failed.</summary>
    Failed,

    /// <summary>The server is unreachable or a backup is late.</summary>
    Warning,

    /// <summary>The agent service does not answer.</summary>
    Stopped,
}

public enum WarningReason
{
    None,
    ServerUnreachable,
    Late,
}

public readonly record struct TrayAssessment(TrayState State, WarningReason Reason = WarningReason.None);

/// <summary>
/// Priority: grey, blue, red, orange, green. A service that does not answer says nothing about the jobs; a run in
/// progress is the news of the moment; a failure outweighs a warning because it needs a person.
/// </summary>
public static class TrayStateResolver
{
    /// <summary>A job whose due time passed by more than this, with nothing running, is late.</summary>
    public static readonly TimeSpan LateTolerance = TimeSpan.FromMinutes(15);

    /// <param name="status">Null when the agent does not answer.</param>
    public static TrayAssessment Resolve(IpcStatus? status, DateTimeOffset now)
    {
        if (status is null)
        {
            return new TrayAssessment(TrayState.Stopped);
        }

        if (status.Running is not null)
        {
            return new TrayAssessment(TrayState.Running);
        }

        var enabled = status.Jobs.Where(j => j.Enabled).ToList();
        if (enabled.Any(j => j.LastOutcome == IpcRunOutcome.Failed))
        {
            return new TrayAssessment(TrayState.Failed);
        }

        if (status.Connection == IpcConnectionState.Disconnected)
        {
            return new TrayAssessment(TrayState.Warning, WarningReason.ServerUnreachable);
        }

        return enabled.Any(j => j.NextRun is { } next && now - next > LateTolerance)
            ? new TrayAssessment(TrayState.Warning, WarningReason.Late)
            : new TrayAssessment(TrayState.Ok);
    }
}
