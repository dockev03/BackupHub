using System.Threading.Channels;
using BackupHub.Domain.Jobs;

namespace BackupHub.Application.Jobs;

public enum RunLiveKind
{
    /// <summary>The run exists (accepted by the agent, or its start was reported).</summary>
    Started,

    /// <summary>Progress of a running run; never stored.</summary>
    Progress,

    /// <summary>The run ended (<see cref="RunLiveEvent.Status"/> says how).</summary>
    Finished,
}

/// <summary>Restic's progress, as the agent reports it: numbers only, never a file name.</summary>
public sealed record RunLiveProgress(
    double PercentDone,
    long FilesDone,
    long TotalFiles,
    long BytesDone,
    long TotalBytes,
    long ErrorCount,
    long SecondsElapsed,
    long SecondsRemaining)
{
    /// <summary>Values from an agent are not trusted: a fraction between 0 and 1, counts of 0 or more.</summary>
    public static RunLiveProgress From(
        double percentDone,
        long filesDone,
        long totalFiles,
        long bytesDone,
        long totalBytes,
        long errorCount,
        long secondsElapsed,
        long secondsRemaining) =>
        new(
            double.IsFinite(percentDone) ? Math.Clamp(percentDone, 0, 1) : 0,
            Math.Max(0, filesDone),
            Math.Max(0, totalFiles),
            Math.Max(0, bytesDone),
            Math.Max(0, totalBytes),
            Math.Max(0, errorCount),
            Math.Max(0, secondsElapsed),
            Math.Max(0, secondsRemaining));
}

/// <summary>
/// A change of a run, for the browser streams (ADR-0015). <see cref="TenantId"/> comes from the agent's certificate or
/// the session, never from a request (S19); it decides who receives the event and is not sent to the browser.
/// </summary>
public sealed record RunLiveEvent(
    Guid TenantId,
    Guid RunId,
    Guid JobId,
    Guid AgentId,
    RunLiveKind Kind,
    RunStatus? Status,
    DateTimeOffset At,
    RunLiveProgress? Progress);

/// <summary>In-memory fan-out of the run events; a subscription belongs to one tenant from the start.</summary>
public interface IRunLiveEvents
{
    /// <summary>Never blocks: a subscriber that falls behind loses its oldest events.</summary>
    void Publish(RunLiveEvent runEvent);

    IRunLiveSubscription Subscribe(Guid tenantId);
}

/// <summary>Dispose to unsubscribe.</summary>
public interface IRunLiveSubscription : IDisposable
{
    ChannelReader<RunLiveEvent> Reader { get; }
}
