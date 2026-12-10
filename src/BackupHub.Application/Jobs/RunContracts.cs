using BackupHub.Domain.Jobs;

namespace BackupHub.Application.Jobs;

/// <summary>A run as the server shows it.</summary>
public sealed record JobRunDto(
    Guid Id,
    Guid JobId,
    Guid AgentId,
    RunTrigger Trigger,
    RunStatus Status,
    DateTimeOffset StartedAt,
    DateTimeOffset? FinishedAt,
    string? SnapshotId,
    long? FilesNew,
    long? FilesChanged,
    long? FilesUnmodified,
    long? DataAddedBytes,
    long? TotalBytesProcessed,
    long? DurationMs,
    string? ErrorMessage);

/// <summary>An agent's <c>JobEvent</c>, already read from the protocol. <c>PROGRESS</c> is not stored.</summary>
/// <param name="Status">The run's state after the event: <see cref="RunStatus.Running"/> for <c>STARTED</c>.</param>
/// <param name="Summary">The summary of a <c>SUCCEEDED</c> event; null when absent or unreadable.</param>
/// <param name="Message">The error of <c>FAILED</c>, or a warning on <c>SUCCEEDED</c>; without secret.</param>
/// <param name="RepositoryInitialized">A <c>SUCCEEDED</c> run created the repository (<c>restic init</c>).</param>
public sealed record JobRunEvent(
    Guid RunId,
    Guid JobId,
    RunTrigger Trigger,
    RunStatus Status,
    long TimestampUnixMs,
    RunSummary? Summary,
    string? Message,
    bool RepositoryInitialized = false);

/// <summary>
/// Where a page of runs ends: the list is ordered by start (latest first) then by id, and the next page starts after this
/// run. Shown to the client as an opaque token it hands back unchanged.
/// </summary>
public sealed record RunPageCursor(DateTimeOffset StartedAt, Guid Id)
{
    public const int TokenMaxLength = 128;

    public string Encode() =>
        Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes($"{StartedAt.UtcTicks}.{Id:N}"))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <returns>False for anything this server did not issue (the API answers 400).</returns>
    public static bool TryParse(string? token, out RunPageCursor? cursor)
    {
        cursor = null;
        if (string.IsNullOrEmpty(token) || token.Length > TokenMaxLength)
        {
            return false;
        }

        var padded = token.Replace('-', '+').Replace('_', '/');
        padded = padded.PadRight(padded.Length + ((4 - (padded.Length % 4)) % 4), '=');
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(padded);
        }
        catch (FormatException)
        {
            return false;
        }

        var parts = System.Text.Encoding.ASCII.GetString(bytes).Split('.');
        if (parts.Length != 2
            || !long.TryParse(parts[0], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var ticks)
            || ticks < 0
            || ticks > DateTimeOffset.MaxValue.Ticks
            || !Guid.TryParseExact(parts[1], "N", out var id))
        {
            return false;
        }

        cursor = new RunPageCursor(new DateTimeOffset(ticks, TimeSpan.Zero), id);
        return true;
    }
}

/// <summary>One page of runs, latest first. <see cref="NextPageToken"/> is null on the last page.</summary>
public sealed record JobRunPage(IReadOnlyList<JobRunDto> Items, string? NextPageToken);

public enum RunEventOutcome
{
    /// <summary>The run was created or changed.</summary>
    Recorded,

    /// <summary>Already known: a replayed event, or an end after the end.</summary>
    Unchanged,

    /// <summary>The job is not one of this agent's in the tenant, or the run belongs to another job or agent.</summary>
    Refused,
}

/// <summary>
/// The runs of the tenant in scope (S19), recorded from the agents. Every write is idempotent (PROTOCOL.md: key
/// <c>run_id</c> + type): the agent replays its events after a reconnection.
/// </summary>
public interface IJobRuns
{
    Task<JobRunDto?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>
    /// Runs of the tenant in scope, latest start first then by id, optionally of one job and/or one agent (another
    /// tenant's id matches nothing). <paramref name="pageSize"/> is checked by the caller.
    /// </summary>
    Task<JobRunPage> ListAsync(Guid? jobId, Guid? agentId, int pageSize, RunPageCursor? after, CancellationToken cancellationToken);

    /// <summary>
    /// The agent accepted a manual run (<c>RunAccepted</c>): the run exists from now on, even if its <c>STARTED</c>
    /// event is lost. No effect when the run is already known.
    /// </summary>
    Task RecordAcceptedAsync(Guid agentId, Guid jobId, Guid runId, CancellationToken cancellationToken);

    /// <summary>
    /// An event of the agent named by the certificate. The job must be one of this agent's (or the run already known
    /// for this job and agent, when the job was deleted since).
    /// </summary>
    Task<RunEventOutcome> RecordEventAsync(Guid agentId, JobRunEvent jobEvent, CancellationToken cancellationToken);

    /// <summary>The agent's heartbeat names its running run: news of it (a lost run comes back).</summary>
    Task ReportRunningAsync(Guid agentId, Guid runId, CancellationToken cancellationToken);

    /// <summary>True when this agent's run of this job is known and still running (progress is only relayed then).</summary>
    Task<bool> IsRunningAsync(Guid agentId, Guid jobId, Guid runId, CancellationToken cancellationToken);

    /// <summary>Marks lost every running run without news since <paramref name="silentSince"/>; returns how many.</summary>
    Task<int> MarkLostAsync(DateTimeOffset silentSince, CancellationToken cancellationToken);
}
