using System.Text.RegularExpressions;

namespace BackupHub.Domain.Maintenance;

/// <summary>How one file of a restore test went (protocol <c>RestoreTestResult</c>).</summary>
public enum RestoreTestFileResult
{
    /// <summary>Restored, and the same SHA-256 as the source, which had not changed since the snapshot.</summary>
    Identical,

    /// <summary>Restored and checked by <c>restic restore --verify</c>; the source changed, is gone or is not a file of the agent (a dump).</summary>
    Verified,

    /// <summary>Restored, but different from a source that had not changed: a problem.</summary>
    Different,

    /// <summary>Not restored, or with another size: a problem.</summary>
    Missing,
}

/// <summary>One file of the sample of a restore test: a path of the snapshot's tree, never a content or a checksum.</summary>
public sealed record RestoreTestFile(string SnapshotId, string Path, long Size, RestoreTestFileResult Result);

/// <summary>What an agent reported of a restore test that ran (protocol <c>RestoreTestReport</c>).</summary>
public sealed record RestoreTestFindings(string? SnapshotId, long CandidateFiles, IReadOnlyList<RestoreTestFile> Files, bool TemporaryFilesLeft);

/// <summary>
/// A restore test of a job (07b, F23, DATA-MODEL.md): the agent restores a random sample of files of the job's latest
/// snapshots into a temporary folder, with <c>restic restore --verify</c>, compares them with their unchanged sources,
/// then deletes the folder. A test that ran ends <see cref="OperationStatus.Succeeded"/>, <see cref="Passed"/> or not;
/// its report (<see cref="Files"/>) is kept and downloadable.
/// </summary>
public sealed partial class RestoreTest : MaintenanceOperation
{
    public const int MinSampleSize = 1;

    public const int MaxSampleSize = 100;

    public const int PathMaxLength = 4096;

    private RestoreTest()
    {
    }

    /// <summary>Files asked for (1 to 100).</summary>
    public int SampleSize { get; private init; }

    /// <summary>Set on success: every file of the sample was restored, none differs from its unchanged source, nothing was left behind.</summary>
    public bool? Passed { get; private set; }

    /// <summary>The newest of the snapshots read (64 hexadecimal digits).</summary>
    public string? SnapshotId { get; private set; }

    /// <summary>Regular files the sample was drawn from.</summary>
    public long? CandidateFiles { get; private set; }

    /// <summary>The report: the sample and how each file went.</summary>
    public List<RestoreTestFile> Files { get; private set; } = [];

    /// <summary>The agent could not delete its temporary folder entirely.</summary>
    public bool TemporaryFilesLeft { get; private set; }

    public static bool IsValidSampleSize(int size) => size is >= MinSampleSize and <= MaxSampleSize;

    public static RestoreTest Request(Guid id, Guid jobId, Guid agentId, int sampleSize, OperationTrigger trigger, Guid? requestedBy, DateTimeOffset now)
    {
        if (!IsValidSampleSize(sampleSize))
        {
            throw new ArgumentOutOfRangeException(nameof(sampleSize), sampleSize, $"Between {MinSampleSize} and {MaxSampleSize}.");
        }

        var at = now.ToUniversalTime();
        return new RestoreTest
        {
            Id = id,
            JobId = jobId,
            AgentId = agentId,
            SampleSize = sampleSize,
            Trigger = trigger,
            RequestedBy = requestedBy,
            Status = OperationStatus.Pending,
            RequestedAt = at,
            LastSeenAt = at,
        };
    }

    /// <summary>The end of the test, once. A success keeps the report, bounded and cleaned (a faulty agent is not trusted).</summary>
    public bool Finish(OperationStatus status, DateTimeOffset finishedAt, long? durationMs, string? message, RestoreTestFindings? findings, DateTimeOffset now)
    {
        if (!End(status, finishedAt, durationMs, message, now))
        {
            return false;
        }

        if (status == OperationStatus.Succeeded)
        {
            var files = (findings?.Files ?? [])
                .Where(f => f is not null && SnapshotIdPattern().IsMatch(f.SnapshotId) && IsTreePath(f.Path) && f.Size >= 0 && Enum.IsDefined(f.Result))
                .Take(MaxSampleSize)
                .ToList();
            SnapshotId = findings?.SnapshotId is { } snapshot && SnapshotIdPattern().IsMatch(snapshot) ? snapshot : null;
            CandidateFiles = Math.Max(findings?.CandidateFiles ?? 0, 0);
            Files = files;
            TemporaryFilesLeft = findings?.TemporaryFilesLeft ?? false;
            var dropped = (findings?.Files.Count ?? 0) != files.Count;
            Passed = files.Count > 0 && !dropped && !TemporaryFilesLeft
                && files.All(f => f.Result is RestoreTestFileResult.Identical or RestoreTestFileResult.Verified);
        }

        return true;
    }

    /// <summary>An absolute path of a snapshot's tree, without NUL or line break.</summary>
    private static bool IsTreePath(string? path) =>
        path is { Length: >= 2 and <= PathMaxLength } && path[0] == '/' && path.AsSpan().IndexOfAny('\0', '\n', '\r') < 0;

    [GeneratedRegex(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex SnapshotIdPattern();
}

/// <summary>How the maintenance pass tests the restores of a job (07b, F23).</summary>
public sealed record RestoreTestSettings(bool Enabled, int IntervalDays, int SampleSize)
{
    public const int DefaultIntervalDays = 7;

    public const int DefaultSampleSize = 10;

    public static readonly RestoreTestSettings Default = new(true, DefaultIntervalDays, DefaultSampleSize);

    public static bool TryValidate(int intervalDays, int sampleSize, out Dictionary<string, string[]> errors)
    {
        errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (!MaintenanceSchedule.IsValidInterval(intervalDays))
        {
            errors["intervalDays"] = [$"Between {MaintenanceSchedule.MinIntervalDays} and {MaintenanceSchedule.MaxIntervalDays}."];
        }

        if (!RestoreTest.IsValidSampleSize(sampleSize))
        {
            errors["sampleSize"] = [$"Between {RestoreTest.MinSampleSize} and {RestoreTest.MaxSampleSize}."];
        }

        return errors.Count == 0;
    }
}
