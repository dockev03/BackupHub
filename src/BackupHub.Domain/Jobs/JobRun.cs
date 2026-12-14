namespace BackupHub.Domain.Jobs;

public enum RunStatus
{
    Running,
    Succeeded,
    Failed,
    Cancelled,

    /// <summary>No news of a running run for <c>BackupHub:Runs:LostAfter</c>; late news of the run still ends it.</summary>
    Lost,
}

public enum RunTrigger
{
    Scheduled,
    Manual,

    /// <summary>Started from the tray client on the machine (09a): audited when the server learns of it.</summary>
    LocalTray,
}

/// <summary>What a successful backup reports (restic <c>summary</c>), bounded.</summary>
public sealed record RunSummary(
    string SnapshotId,
    long FilesNew,
    long FilesChanged,
    long FilesUnmodified,
    long DataAddedBytes,
    long TotalBytesProcessed,
    long DurationMs)
{
    /// <summary>restic ids are 64 hexadecimal characters.</summary>
    public const int SnapshotIdMaxLength = 64;

    /// <summary>Null when a field is out of range: a faulty agent's summary is not stored.</summary>
    public static RunSummary? TryCreate(
        string snapshotId,
        long filesNew,
        long filesChanged,
        long filesUnmodified,
        long dataAddedBytes,
        long totalBytesProcessed,
        long durationMs)
    {
        ArgumentNullException.ThrowIfNull(snapshotId);
        return snapshotId.Length is 0 or > SnapshotIdMaxLength
            || !snapshotId.All(char.IsAsciiHexDigitLower)
            || filesNew < 0 || filesChanged < 0 || filesUnmodified < 0
            || dataAddedBytes < 0 || totalBytesProcessed < 0 || durationMs < 0
            ? null
            : new RunSummary(snapshotId, filesNew, filesChanged, filesUnmodified, dataAddedBytes, totalBytesProcessed, durationMs);
    }
}

/// <summary>
/// One execution of a job (DATA-MODEL.md), identified by the <c>run_id</c> the agent generated. Built from the agent's
/// answer (<c>RunAccepted</c>) and events, which may arrive twice or out of order: every transition is idempotent and
/// a final state never changes again, except <see cref="RunStatus.Lost"/>, which late news ends or revives.
/// </summary>
public sealed class JobRun
{
    /// <summary>Longest message kept from the agent (error, or the warning of a run that succeeded).</summary>
    public const int MessageMaxLength = 1024;

    /// <summary>An event time further than this in the future is the agent's clock drifting: the server's time is used.</summary>
    public static readonly TimeSpan MaxClockSkew = TimeSpan.FromMinutes(5);

    private JobRun()
    {
    }

    public Guid Id { get; private init; }

    public Guid TenantId { get; private init; }

    public Guid JobId { get; private init; }

    public Guid AgentId { get; private init; }

    public RunTrigger Trigger { get; private init; }

    public RunStatus Status { get; private set; }

    public DateTimeOffset StartedAt { get; private set; }

    public DateTimeOffset? FinishedAt { get; private set; }

    /// <summary>Server time of the last news of the run (event, or heartbeat naming it): drives <see cref="RunStatus.Lost"/>.</summary>
    public DateTimeOffset LastSeenAt { get; private set; }

    public string? SnapshotId { get; private set; }

    public long? FilesNew { get; private set; }

    public long? FilesChanged { get; private set; }

    public long? FilesUnmodified { get; private set; }

    public long? DataAddedBytes { get; private set; }

    public long? TotalBytesProcessed { get; private set; }

    public long? DurationMs { get; private set; }

    /// <summary>The agent's message, without secret (the agent masks it): an error, or a warning on success.</summary>
    public string? ErrorMessage { get; private set; }

    public static bool IsFinal(RunStatus status) => status is RunStatus.Succeeded or RunStatus.Failed or RunStatus.Cancelled;

    /// <summary>The time of an agent event: its own clock, unless unset or too far in the future.</summary>
    public static DateTimeOffset EventTime(long unixMs, DateTimeOffset now)
    {
        if (unixMs <= 0 || unixMs > (now + MaxClockSkew).ToUnixTimeMilliseconds())
        {
            return now.ToUniversalTime();
        }

        return DateTimeOffset.FromUnixTimeMilliseconds(unixMs);
    }

    /// <summary>A run that started: from <c>RunAccepted</c> or a <c>STARTED</c> event.</summary>
    public static JobRun Start(Guid id, Guid jobId, Guid agentId, RunTrigger trigger, DateTimeOffset startedAt, DateTimeOffset now) =>
        new()
        {
            Id = id,
            JobId = jobId,
            AgentId = agentId,
            Trigger = trigger,
            Status = RunStatus.Running,
            StartedAt = startedAt.ToUniversalTime(),
            LastSeenAt = now.ToUniversalTime(),
        };

    /// <summary>A run known by its end only: its start was lost (agent restarted, or more than 64 events offline).</summary>
    public static JobRun Ended(
        Guid id,
        Guid jobId,
        Guid agentId,
        RunTrigger trigger,
        RunStatus status,
        DateTimeOffset finishedAt,
        RunSummary? summary,
        string? message,
        DateTimeOffset now)
    {
        var startedAt = summary is null ? finishedAt : finishedAt - TimeSpan.FromMilliseconds(summary.DurationMs);
        var run = Start(id, jobId, agentId, trigger, startedAt, now);
        run.Finish(status, finishedAt, summary, message, now);
        return run;
    }

    /// <summary>The same run as the one an event names: another job or agent is a faulty agent, not this run.</summary>
    public bool Matches(Guid jobId, Guid agentId) => JobId == jobId && AgentId == agentId;

    /// <summary>
    /// News that the run is still running (<c>STARTED</c> again, heartbeat): a lost run comes back. No effect on an
    /// ended run. True when something changed.
    /// </summary>
    public bool Seen(DateTimeOffset now)
    {
        if (IsFinal(Status))
        {
            return false;
        }

        if (Status == RunStatus.Lost)
        {
            Status = RunStatus.Running;
            FinishedAt = null;
        }

        LastSeenAt = now.ToUniversalTime();
        return true;
    }

    /// <summary>
    /// The end of the run. Applied once: a second end (replayed event) is ignored. A lost run accepts it.
    /// </summary>
    /// <returns>True when the run changed.</returns>
    public bool Finish(RunStatus status, DateTimeOffset finishedAt, RunSummary? summary, string? message, DateTimeOffset now)
    {
        if (!IsFinal(status))
        {
            throw new ArgumentOutOfRangeException(nameof(status), status, "Only a final status ends a run.");
        }

        if (IsFinal(Status))
        {
            return false;
        }

        Status = status;
        var finished = finishedAt.ToUniversalTime();
        FinishedAt = finished < StartedAt ? StartedAt : finished;
        LastSeenAt = now.ToUniversalTime();
        ErrorMessage = Bounded(message);
        if (status == RunStatus.Succeeded && summary is not null)
        {
            SnapshotId = summary.SnapshotId;
            FilesNew = summary.FilesNew;
            FilesChanged = summary.FilesChanged;
            FilesUnmodified = summary.FilesUnmodified;
            DataAddedBytes = summary.DataAddedBytes;
            TotalBytesProcessed = summary.TotalBytesProcessed;
            DurationMs = summary.DurationMs;
        }
        else
        {
            DurationMs = (long)(FinishedAt.Value - StartedAt).TotalMilliseconds;
        }

        return true;
    }

    /// <summary>
    /// A running run without news since <paramref name="silentSince"/> is lost. The store applies the same rule in one
    /// statement (a concurrent end must win).
    /// </summary>
    public bool MarkLostIfSilent(DateTimeOffset silentSince, DateTimeOffset now)
    {
        if (Status != RunStatus.Running || LastSeenAt >= silentSince)
        {
            return false;
        }

        Status = RunStatus.Lost;
        FinishedAt = now.ToUniversalTime();
        return true;
    }

    private static string? Bounded(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return null;
        }

        // PostgreSQL text refuses NUL; the agent never sends one, a faulty agent is not trusted.
        var clean = message.Replace("\0", string.Empty, StringComparison.Ordinal).Trim();
        return clean.Length == 0 ? null : clean.Length <= MessageMaxLength ? clean : clean[..MessageMaxLength];
    }
}
