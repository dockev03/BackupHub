using System.Globalization;
using System.Text.RegularExpressions;

namespace BackupHub.Domain.Databases;

public enum DatabaseRestoreStatus
{
    /// <summary>Recorded and sent to the agent; no news yet.</summary>
    Pending,

    Running,
    Succeeded,
    Failed,
    Cancelled,

    /// <summary>No news for too long: the agent stopped, or its events were lost. Late news ends or revives it.</summary>
    Lost,
}

/// <summary>
/// The restore of one database snapshot into an instance of the same agent (06b, F22, DATA-MODEL.md): requested by an
/// administrator, run by the agent, which reports with the events of the run slot (trigger <c>DATABASE_RESTORE</c>,
/// run id = this id). Every transition is idempotent, a final state never changes again, except
/// <see cref="DatabaseRestoreStatus.Lost"/>. Never a secret.
/// </summary>
public sealed partial class DatabaseRestore
{
    public const string Latest = "latest";

    /// <summary>Longest message kept from the agent.</summary>
    public const int MessageMaxLength = 1024;

    public const int SnapshotMaxLength = 64;

    private const string DefaultNameSuffix = "_restore_";

    private DatabaseRestore()
    {
    }

    public Guid Id { get; private init; }

    public Guid TenantId { get; private init; }

    public Guid AgentId { get; private init; }

    /// <summary>The job whose repository holds the snapshot.</summary>
    public Guid JobId { get; private init; }

    public Guid SourceInstanceId { get; private init; }

    public string Database { get; private init; } = string.Empty;

    /// <summary><see cref="Latest"/> or a snapshot id.</summary>
    public string Snapshot { get; private init; } = Latest;

    public Guid TargetInstanceId { get; private init; }

    public string TargetDatabase { get; private init; } = string.Empty;

    /// <summary>The target may exist: the administrator typed its name and gave a TOTP code.</summary>
    public bool Overwrite { get; private init; }

    public Guid RequestedBy { get; private init; }

    public DatabaseRestoreStatus Status { get; private set; }

    public DateTimeOffset RequestedAt { get; private init; }

    public DateTimeOffset? StartedAt { get; private set; }

    public DateTimeOffset? FinishedAt { get; private set; }

    /// <summary>Server time of the last news (event, or heartbeat naming the restore): drives <see cref="DatabaseRestoreStatus.Lost"/>.</summary>
    public DateTimeOffset LastSeenAt { get; private set; }

    /// <summary>What the database client received, on success.</summary>
    public long? BytesRestored { get; private set; }

    public long? DurationMs { get; private set; }

    /// <summary>The agent's message (masked by the agent), or the reason the agent did not take the restore.</summary>
    public string? Message { get; private set; }

    public static bool IsFinal(DatabaseRestoreStatus status) =>
        status is DatabaseRestoreStatus.Succeeded or DatabaseRestoreStatus.Failed or DatabaseRestoreStatus.Cancelled;

    /// <summary><see cref="Latest"/>, or a snapshot id: 8 to 64 lowercase hexadecimal digits (restic accepts a prefix).</summary>
    public static bool IsSnapshot(string? snapshot) =>
        string.Equals(snapshot, Latest, StringComparison.Ordinal) || (snapshot is not null && SnapshotId().IsMatch(snapshot));

    /// <summary>
    /// <c>&lt;base&gt;_restore_&lt;AAAAMMJJ&gt;</c> (UTC date), the base cut so that the name keeps the 64 characters of
    /// <see cref="DatabaseNames.IsDatabaseName"/>.
    /// </summary>
    public static string DefaultTargetName(string database, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(database);
        var suffix = DefaultNameSuffix + now.UtcDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var room = DatabaseNames.MaxDatabaseNameLength - suffix.Length;
        return (database.Length <= room ? database : database[..room]) + suffix;
    }

    /// <summary>A restore the server is about to send. Every field is checked by the caller; the names again here.</summary>
    public static DatabaseRestore Request(
        Guid id,
        Guid agentId,
        Guid jobId,
        Guid sourceInstanceId,
        string database,
        string snapshot,
        Guid targetInstanceId,
        string targetDatabase,
        bool overwrite,
        Guid requestedBy,
        DateTimeOffset now)
    {
        if (!DatabaseNames.IsDatabaseName(database) || !DatabaseNames.IsDatabaseName(targetDatabase))
        {
            throw new ArgumentException("Not a valid database name.", nameof(database));
        }

        if (!IsSnapshot(snapshot))
        {
            throw new ArgumentException("Not a valid snapshot.", nameof(snapshot));
        }

        var at = now.ToUniversalTime();
        return new DatabaseRestore
        {
            Id = id,
            AgentId = agentId,
            JobId = jobId,
            SourceInstanceId = sourceInstanceId,
            Database = database,
            Snapshot = snapshot,
            TargetInstanceId = targetInstanceId,
            TargetDatabase = targetDatabase,
            Overwrite = overwrite,
            RequestedBy = requestedBy,
            Status = DatabaseRestoreStatus.Pending,
            RequestedAt = at,
            LastSeenAt = at,
        };
    }

    /// <summary>The same restore as an event names: another job or agent is a faulty agent.</summary>
    public bool Matches(Guid jobId, Guid agentId) => JobId == jobId && AgentId == agentId;

    /// <summary><c>STARTED</c>, or a heartbeat naming the restore: running from now on (a lost one comes back). True when something changed.</summary>
    public bool Seen(DateTimeOffset at, DateTimeOffset now)
    {
        if (IsFinal(Status))
        {
            return false;
        }

        if (Status is DatabaseRestoreStatus.Pending or DatabaseRestoreStatus.Lost)
        {
            Status = DatabaseRestoreStatus.Running;
            FinishedAt = null;
            StartedAt ??= at.ToUniversalTime();
        }

        LastSeenAt = now.ToUniversalTime();
        return true;
    }

    /// <summary>The end, applied once (a replayed event changes nothing); a pending or lost restore accepts it.</summary>
    /// <returns>True when the restore changed.</returns>
    public bool Finish(DatabaseRestoreStatus status, DateTimeOffset finishedAt, long? bytes, long? durationMs, string? message, DateTimeOffset now)
    {
        if (!IsFinal(status))
        {
            throw new ArgumentOutOfRangeException(nameof(status), status, "Only a final status ends a restore.");
        }

        if (IsFinal(Status))
        {
            return false;
        }

        Status = status;
        var finished = finishedAt.ToUniversalTime();
        StartedAt ??= durationMs is > 0 ? finished - TimeSpan.FromMilliseconds(durationMs.Value) : finished;
        FinishedAt = finished < StartedAt ? StartedAt : finished;
        LastSeenAt = now.ToUniversalTime();
        Message = Bounded(message);
        if (status == DatabaseRestoreStatus.Succeeded)
        {
            BytesRestored = bytes is >= 0 ? bytes : null;
            DurationMs = durationMs is >= 0 ? durationMs : null;
        }
        else
        {
            DurationMs = (long)(FinishedAt.Value - StartedAt.Value).TotalMilliseconds;
        }

        return true;
    }

    /// <summary>A pending or running restore without news since <paramref name="silentSince"/> is lost.</summary>
    public bool MarkLostIfSilent(DateTimeOffset silentSince, DateTimeOffset now)
    {
        if (Status is not (DatabaseRestoreStatus.Pending or DatabaseRestoreStatus.Running) || LastSeenAt >= silentSince)
        {
            return false;
        }

        Status = DatabaseRestoreStatus.Lost;
        FinishedAt = now.ToUniversalTime();
        return true;
    }

    private static string? Bounded(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return null;
        }

        // PostgreSQL text refuses NUL; a faulty agent is not trusted.
        var clean = message.Replace("\0", string.Empty, StringComparison.Ordinal).Trim();
        return clean.Length == 0 ? null : clean.Length <= MessageMaxLength ? clean : clean[..MessageMaxLength];
    }

    [GeneratedRegex(@"\A[0-9a-f]{8,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex SnapshotId();
}
