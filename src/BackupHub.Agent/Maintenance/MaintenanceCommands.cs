using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using BackupHub.Agent.Jobs;
using BackupHub.Agent.Restores;
using BackupHub.Agent.Snapshots;
using BackupHub.Contracts.V1;

namespace BackupHub.Agent.Maintenance;

/// <summary>A <c>CheckRepository</c> request (07b, F20), checked by the agent.</summary>
public sealed record IntegrityCheckRequest(Guid CheckId, Guid JobId, int ReadDataPercent);

/// <summary>A <c>VerifyRestore</c> request (07b, F23), checked by the agent.</summary>
public sealed record RestoreTestRequest(Guid TestId, Guid JobId, int SampleSize);

/// <summary>A <c>ForgetSnapshots</c> request (07b, F26), checked by the agent.</summary>
public sealed record SnapshotDeletionRequest(Guid DeletionId, Guid JobId, IReadOnlyList<string> SnapshotIds, int MinimumAgeDays);

/// <summary>One file of a snapshot's tree, as <c>restic ls --json</c> lists it (modification time to the 100 ns).</summary>
public sealed record SnapshotFile(string SnapshotId, string Path, long Size, DateTimeOffset Modified);

/// <summary>What <c>restic check --json</c> said.</summary>
public sealed record CheckOutput(bool SummaryRead, long ErrorCount, IReadOnlyList<string> BrokenPacks);

/// <summary>
/// The checks, arguments and readings of the maintenance commands (07b; PROTOCOL.md, "Intégrité, test de restauration
/// et suppression"). The server sends ids and numbers only: every restic argument is built here, every snapshot id and
/// path read back from restic is checked again before it is used.
/// </summary>
public static partial class MaintenanceCommands
{
    public const int MaxSampleSize = 100;

    public const int MaxSnapshotsToDelete = 100;

    public const int MaxMinimumAgeDays = 365;

    /// <summary>A sampled file is at most this big: a test must not download a huge file (a larger one is never drawn).</summary>
    public const long MaxSampleFileBytes = 1L << 30;

    /// <summary>Snapshots read by a restore test: the newest of each kind, at most this many groups.</summary>
    public const int MaxSnapshotGroups = 16;

    public const int MaxBrokenPacks = 20;

    public const int MaxErrors = 20;

    public const int MaxErrorLength = 1024;

    /// <summary>The minimum age when an old server sends none (S15 default).</summary>
    public const int DefaultMinimumAgeDays = 7;

    public static IntegrityCheckRequest? TryCreate(CheckRepository message, out string error)
    {
        ArgumentNullException.ThrowIfNull(message);
        error = string.Empty;
        if (!TryIds(message.CheckId, message.JobId, out var checkId, out var jobId))
        {
            error = "Invalid check id or job id.";
            return null;
        }

        if (message.ReadDataPercent > 100)
        {
            error = "The share of the data to read is between 0 and 100.";
            return null;
        }

        return new IntegrityCheckRequest(checkId, jobId, (int)message.ReadDataPercent);
    }

    public static RestoreTestRequest? TryCreate(VerifyRestore message, out string error)
    {
        ArgumentNullException.ThrowIfNull(message);
        error = string.Empty;
        if (!TryIds(message.TestId, message.JobId, out var testId, out var jobId))
        {
            error = "Invalid test id or job id.";
            return null;
        }

        if (message.SampleSize is 0 or > MaxSampleSize)
        {
            error = $"The sample has 1 to {MaxSampleSize} files.";
            return null;
        }

        return new RestoreTestRequest(testId, jobId, (int)message.SampleSize);
    }

    public static SnapshotDeletionRequest? TryCreate(ForgetSnapshots message, out string error)
    {
        ArgumentNullException.ThrowIfNull(message);
        error = string.Empty;
        if (!TryIds(message.DeletionId, message.JobId, out var deletionId, out var jobId))
        {
            error = "Invalid deletion id or job id.";
            return null;
        }

        if (message.SnapshotIds.Count is 0 or > MaxSnapshotsToDelete
            || !message.SnapshotIds.All(IsFullSnapshotId)
            || message.SnapshotIds.Distinct(StringComparer.Ordinal).Count() != message.SnapshotIds.Count)
        {
            error = $"1 to {MaxSnapshotsToDelete} distinct full snapshot ids (64 lowercase hexadecimal digits).";
            return null;
        }

        if (message.MinimumAgeDays is 0 or > MaxMinimumAgeDays)
        {
            error = $"The minimum age is 1 to {MaxMinimumAgeDays} days.";
            return null;
        }

        return new SnapshotDeletionRequest(deletionId, jobId, [.. message.SnapshotIds], (int)message.MinimumAgeDays);
    }

    public static bool IsFullSnapshotId(string? value) => value is not null && FullSnapshotId().IsMatch(value);

    /// <summary><c>check</c>, reading <paramref name="percent"/> % of the data when above 0. A number we checked, never text.</summary>
    public static List<string> CheckArguments(int percent) =>
        percent > 0
            ? ["check", $"--read-data-subset={percent.ToString(CultureInfo.InvariantCulture)}%"]
            : ["check"];

    /// <summary>The newest snapshot of each tag set of the job (paths, each database, each Compose project).</summary>
    public static List<string> LatestSnapshotsArguments(Guid jobId) =>
        ["--no-lock", "snapshots", "--tag", BackupExecutor.JobTag(jobId), "--group-by", "tags", "--latest", "1"];

    /// <summary>Every node of a snapshot, recursively (no path: the whole tree).</summary>
    public static List<string> LsAllArguments(string snapshotId) => ["--no-lock", "ls", "--", snapshotId];

    /// <summary>
    /// <c>restore --verify</c> of chosen files into a new folder: one <c>--include</c> per path (paths with a pattern
    /// character are never drawn), never <c>--overwrite</c>.
    /// </summary>
    public static List<string> VerifyRestoreArguments(string snapshotId, IEnumerable<string> paths, string target)
    {
        List<string> arguments = ["restore", "--verify", "--target", target];
        foreach (var path in paths)
        {
            arguments.Add("--include");
            arguments.Add(path);
        }

        arguments.Add("--");
        arguments.Add(snapshotId);
        return arguments;
    }

    public static List<string> ForgetArguments(IEnumerable<string> snapshotIds) => ["forget", "--", .. snapshotIds];

    public static List<string> PruneArguments() => ["prune"];

    /// <summary>
    /// The <c>summary</c> line of <c>restic check --json</c> (standard output): <c>num_errors</c> and <c>broken_packs</c>
    /// (pack ids only, at most <see cref="MaxBrokenPacks"/>).
    /// </summary>
    public static CheckOutput ParseCheck(string standardOutput)
    {
        ArgumentNullException.ThrowIfNull(standardOutput);
        foreach (var line in Lines(standardOutput).Reverse())
        {
            if (Json(line) is not { } root || Text(root, "message_type") != "summary")
            {
                continue;
            }

            var errors = root.TryGetProperty("num_errors", out var count) && count.ValueKind == JsonValueKind.Number && count.TryGetInt64(out var n) && n > 0 ? n : 0;
            var packs = new List<string>();
            if (root.TryGetProperty("broken_packs", out var broken) && broken.ValueKind == JsonValueKind.Array)
            {
                packs.AddRange(broken.EnumerateArray()
                    .Where(p => p.ValueKind == JsonValueKind.String)
                    .Select(p => p.GetString()!)
                    .Where(IsFullSnapshotId)
                    .Distinct(StringComparer.Ordinal)
                    .Take(MaxBrokenPacks));
            }

            return new CheckOutput(true, errors, packs);
        }

        return new CheckOutput(false, 0, []);
    }

    /// <summary>
    /// restic's error messages from its error output (<c>error</c> and <c>exit_error</c> lines, or plain lines), each
    /// cleaned of control characters, bounded, at most <see cref="MaxErrors"/>.
    /// </summary>
    public static List<string> ErrorMessages(string standardError)
    {
        ArgumentNullException.ThrowIfNull(standardError);
        var messages = new List<string>();
        foreach (var line in Lines(standardError))
        {
            var message = Json(line) is { } root ? Text(root, "message") : line;
            if (message is null)
            {
                continue;
            }

            var clean = string.Join(' ', new string([.. message.Select(c => char.IsControl(c) ? ' ' : c)]).Split(' ', StringSplitOptions.RemoveEmptyEntries));
            if (clean.Length == 0)
            {
                continue;
            }

            messages.Add(clean.Length <= MaxErrorLength ? clean : clean[..(MaxErrorLength - 1)] + "…");
            if (messages.Count == MaxErrors)
            {
                break;
            }
        }

        return messages;
    }

    /// <summary>The snapshots of <c>restic snapshots --group-by tags --json</c>, newest first, within <see cref="MaxSnapshotGroups"/>.</summary>
    public static List<SnapshotInfo> ParseLatestSnapshots(string output, Guid jobId)
    {
        ArgumentNullException.ThrowIfNull(output);
        var jobTag = BackupExecutor.JobTag(jobId);
        var snapshots = new List<SnapshotInfo>();
        try
        {
            using var document = JsonDocument.Parse(output.Trim());
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            foreach (var group in document.RootElement.EnumerateArray())
            {
                // Grouped: [{ group_key, snapshots: [...] }]; a bare snapshot is read too.
                var elements = group.ValueKind == JsonValueKind.Object && group.TryGetProperty("snapshots", out var inner) && inner.ValueKind == JsonValueKind.Array
                    ? inner.EnumerateArray().ToList()
                    : [group];
                snapshots.AddRange(elements.Select(SnapshotCommands.ToSnapshot).OfType<SnapshotInfo>().Where(s => s.Tags.Contains(jobTag)));
            }
        }
        catch (JsonException)
        {
            return [];
        }

        return [.. snapshots.DistinctBy(s => s.Id).OrderByDescending(s => s.TimeUnixMs).ThenBy(s => s.Id, StringComparer.Ordinal).Take(MaxSnapshotGroups)];
    }

    /// <summary>
    /// A regular file of one line of <c>restic ls --json</c> that a test may draw: a tree path restic will not read as a
    /// pattern, a size within <see cref="MaxSampleFileBytes"/>, a readable modification time. Null otherwise.
    /// </summary>
    public static SnapshotFile? ParseFile(string snapshotId, string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        if (!line.StartsWith('{') || !line.Contains("\"file\"", StringComparison.Ordinal))
        {
            return null;
        }

        if (Json(line) is not { } root || Text(root, "struct_type") != "node" || Text(root, "type") != "file"
            || Text(root, "path") is not { } path || !FileRestoreCommands.IsRestorablePath(path)
            || !root.TryGetProperty("size", out var sizeElement) || !sizeElement.TryGetInt64(out var size) || size is < 0 or > MaxSampleFileBytes
            || ParseTime(Text(root, "mtime")) is not { } modified)
        {
            return null;
        }

        return new SnapshotFile(snapshotId, path, size, modified);
    }

    /// <summary>An RFC 3339 time with up to nine fractional digits, kept to the 100 ns (.NET's resolution).</summary>
    public static DateTimeOffset? ParseTime(string? text)
    {
        if (text is null || TimeWithFraction().Match(text) is not { Success: true } match)
        {
            return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var plain) ? plain : null;
        }

        var fraction = match.Groups["fraction"].Value;
        var trimmed = match.Groups["head"].Value + "." + (fraction.Length > 7 ? fraction[..7] : fraction) + match.Groups["zone"].Value;
        return DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed) ? parsed : null;
    }

    /// <summary>
    /// The local path of a snapshot's tree path: the same on Linux and macOS, <c>/C/Users/x</c> as <c>C:\Users\x</c> on
    /// Windows (restic's form of a drive). Null when it cannot be a local path.
    /// </summary>
    public static string? NativePath(string treePath, bool windows)
    {
        ArgumentNullException.ThrowIfNull(treePath);
        if (!windows)
        {
            return treePath;
        }

        if (treePath.Length < 3 || treePath[0] != '/' || !char.IsAsciiLetter(treePath[1]) || (treePath.Length > 2 && treePath[2] != '/'))
        {
            return null;
        }

        return char.ToUpperInvariant(treePath[1]) + ":" + treePath[2..].Replace('/', '\\');
    }

    /// <summary>Where <c>restic restore --target</c> writes a tree path: below the target, drive letter as a folder.</summary>
    public static string RestoredPath(string target, string treePath) =>
        Path.Combine(target, treePath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));

    private static bool TryIds(string first, string second, out Guid firstId, out Guid secondId)
    {
        secondId = Guid.Empty;
        return Guid.TryParseExact(first, "D", out firstId) && firstId != Guid.Empty
            && Guid.TryParseExact(second, "D", out secondId) && secondId != Guid.Empty;
    }

    private static IEnumerable<string> Lines(string text) => text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0);

    private static JsonElement? Json(string line)
    {
        if (!line.StartsWith('{'))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(line);
            return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.Clone() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    [GeneratedRegex(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex FullSnapshotId();

    [GeneratedRegex(@"\A(?<head>\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2})\.(?<fraction>\d{1,9})(?<zone>Z|[+-]\d{2}:\d{2})\z", RegexOptions.CultureInvariant)]
    private static partial Regex TimeWithFraction();
}
