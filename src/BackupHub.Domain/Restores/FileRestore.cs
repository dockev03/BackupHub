using System.Text.RegularExpressions;

namespace BackupHub.Domain.Restores;

public enum FileRestoreStatus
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
/// The restore of files from a snapshot of a job (07a-2, F21, F25, DATA-MODEL.md): requested by an administrator, run
/// by the target agent (the job's own, or another agent of the tenant), which writes into a new folder of its local
/// <c>restoreDirectory</c> and reports with the events of the run slot (trigger <c>FILE_RESTORE</c>, run id = this id).
/// The target agent gets the secrets of the source repository once, while the restore waits or runs. Every transition
/// is idempotent, a final state never changes again, except <see cref="FileRestoreStatus.Lost"/>. Never a secret.
/// </summary>
public sealed partial class FileRestore
{
    public const int MaxPaths = 100;

    public const int PathMaxLength = 4096;

    public const int SnapshotMaxLength = 64;

    /// <summary>Longest message kept from the agent.</summary>
    public const int MessageMaxLength = 1024;

    /// <summary>Longest restore folder kept from the agent.</summary>
    public const int DirectoryMaxLength = 1024;

    /// <summary>Line breaks, NUL, and what restic reads as a pattern in <c>--include</c> (<c>\</c> being its escape).</summary>
    private static readonly System.Buffers.SearchValues<char> Refused = System.Buffers.SearchValues.Create("\0\n\r*?[]\\");

    private FileRestore()
    {
    }

    public Guid Id { get; private init; }

    public Guid TenantId { get; private init; }

    /// <summary>The job whose repository holds the snapshot.</summary>
    public Guid JobId { get; private init; }

    /// <summary>The job's agent, whose repository is read.</summary>
    public Guid SourceAgentId { get; private init; }

    /// <summary>The agent that restores; another agent than the source for F25.</summary>
    public Guid TargetAgentId { get; private init; }

    /// <summary>A snapshot id (8 to 64 lowercase hexadecimal digits).</summary>
    public string SnapshotId { get; private init; } = string.Empty;

    /// <summary>Paths of the snapshot's tree; empty: the whole snapshot.</summary>
    public List<string> Paths { get; private init; } = [];

    public Guid RequestedBy { get; private init; }

    public FileRestoreStatus Status { get; private set; }

    public DateTimeOffset RequestedAt { get; private init; }

    public DateTimeOffset? StartedAt { get; private set; }

    public DateTimeOffset? FinishedAt { get; private set; }

    /// <summary>Server time of the last news (event, or heartbeat naming the restore): drives <see cref="FileRestoreStatus.Lost"/>.</summary>
    public DateTimeOffset LastSeenAt { get; private set; }

    /// <summary>When the target agent received the secrets of the source repository: once only (set by one conditional update).</summary>
    public DateTimeOffset? SecretsIssuedAt { get; private set; }

    /// <summary>The folder the agent restores into, as it reported it.</summary>
    public string? RestoreDirectory { get; private set; }

    /// <summary>Files and folders written, on success.</summary>
    public long? EntriesRestored { get; private set; }

    public long? BytesRestored { get; private set; }

    public long? DurationMs { get; private set; }

    /// <summary>The agent's message (masked by the agent), or the reason the agent did not take the restore.</summary>
    public string? Message { get; private set; }

    public bool CrossAgent => SourceAgentId != TargetAgentId;

    public static bool IsFinal(FileRestoreStatus status) =>
        status is FileRestoreStatus.Succeeded or FileRestoreStatus.Failed or FileRestoreStatus.Cancelled;

    /// <summary>A snapshot id: 8 to 64 lowercase hexadecimal digits (restic accepts a prefix). Never <c>latest</c>.</summary>
    public static bool IsSnapshotId(string? snapshot) => snapshot is not null && SnapshotIdPattern().IsMatch(snapshot);

    /// <summary>
    /// A path of a snapshot's tree as the agent accepts it (PROTOCOL.md, "Restauration de fichiers"): absolute with
    /// <c>/</c> separators (<c>/C/Users/...</c> for a Windows agent), not <c>/</c> itself, without empty, <c>.</c> or
    /// <c>..</c> segment, trailing <c>/</c>, NUL or line break, and never a restic pattern (<c>* ? [ ] \</c>).
    /// </summary>
    public static bool IsRestorablePath(string? path)
    {
        if (path is null || path.Length is < 2 or > PathMaxLength || path[0] != '/')
        {
            return false;
        }

        if (path.AsSpan().IndexOfAny(Refused) >= 0)
        {
            return false;
        }

        foreach (var segment in path[1..].Split('/'))
        {
            if (segment is "" or "." or "..")
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>A restore the server is about to send. The caller checked the agents and the job; the values again here.</summary>
    public static FileRestore Request(
        Guid id,
        Guid jobId,
        Guid sourceAgentId,
        Guid targetAgentId,
        string snapshotId,
        IReadOnlyCollection<string> paths,
        Guid requestedBy,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (!IsSnapshotId(snapshotId))
        {
            throw new ArgumentException("Not a valid snapshot id.", nameof(snapshotId));
        }

        if (paths.Count > MaxPaths || !paths.All(IsRestorablePath))
        {
            throw new ArgumentException("Not a valid selection of paths.", nameof(paths));
        }

        var at = now.ToUniversalTime();
        return new FileRestore
        {
            Id = id,
            JobId = jobId,
            SourceAgentId = sourceAgentId,
            TargetAgentId = targetAgentId,
            SnapshotId = snapshotId,
            Paths = [.. paths.Distinct(StringComparer.Ordinal)],
            RequestedBy = requestedBy,
            Status = FileRestoreStatus.Pending,
            RequestedAt = at,
            LastSeenAt = at,
        };
    }

    /// <summary>The same restore as an event names: another job, or an agent other than the target, is a faulty agent.</summary>
    public bool Matches(Guid jobId, Guid agentId) => JobId == jobId && TargetAgentId == agentId;

    /// <summary><c>STARTED</c>, or a heartbeat naming the restore: running from now on (a lost one comes back). True when something changed.</summary>
    public bool Seen(DateTimeOffset at, DateTimeOffset now, string? directory = null)
    {
        if (IsFinal(Status))
        {
            return false;
        }

        if (Status is FileRestoreStatus.Pending or FileRestoreStatus.Lost)
        {
            Status = FileRestoreStatus.Running;
            FinishedAt = null;
            StartedAt ??= at.ToUniversalTime();
        }

        NoteDirectory(directory);
        LastSeenAt = now.ToUniversalTime();
        return true;
    }

    /// <summary>The end, applied once (a replayed event changes nothing); a pending or lost restore accepts it.</summary>
    /// <returns>True when the restore changed.</returns>
    public bool Finish(
        FileRestoreStatus status,
        DateTimeOffset finishedAt,
        long? entries,
        long? bytes,
        long? durationMs,
        string? message,
        string? directory,
        DateTimeOffset now)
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
        Message = Bounded(message, MessageMaxLength);
        NoteDirectory(directory);
        if (status == FileRestoreStatus.Succeeded)
        {
            EntriesRestored = entries is >= 0 ? entries : null;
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
        if (Status is not (FileRestoreStatus.Pending or FileRestoreStatus.Running) || LastSeenAt >= silentSince)
        {
            return false;
        }

        Status = FileRestoreStatus.Lost;
        FinishedAt = now.ToUniversalTime();
        return true;
    }

    /// <summary>The folder the agent named, kept once (a faulty agent cannot move it afterwards).</summary>
    private void NoteDirectory(string? directory)
    {
        if (RestoreDirectory is null && Bounded(directory, DirectoryMaxLength) is { } clean && !clean.Contains('\n', StringComparison.Ordinal))
        {
            RestoreDirectory = clean;
        }
    }

    private static string? Bounded(string? text, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        // PostgreSQL text refuses NUL; a faulty agent is not trusted.
        var clean = text.Replace("\0", string.Empty, StringComparison.Ordinal).Trim();
        return clean.Length == 0 ? null : clean.Length <= maxLength ? clean : clean[..maxLength];
    }

    [GeneratedRegex(@"\A[0-9a-f]{8,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex SnapshotIdPattern();
}
