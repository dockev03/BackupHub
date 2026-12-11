using System.Globalization;
using System.Text.Json;
using BackupHub.Agent.Snapshots;
using BackupHub.Contracts.V1;

namespace BackupHub.Agent.Restores;

/// <summary>A <c>RestoreFiles</c> request (07a-2), every part checked by the agent.</summary>
/// <param name="Paths">Paths of the snapshot's tree, distinct; empty: the whole snapshot.</param>
public sealed record FileRestoreRequest(Guid RestoreId, Guid JobId, string SnapshotId, IReadOnlyList<string> Paths)
{
    public override string ToString() => $"FileRestoreRequest {{ RestoreId = {RestoreId}, JobId = {JobId}, SnapshotId = {SnapshotId}, Paths = {Paths.Count} }}";
}

/// <summary>What <c>restic restore --json</c> reported at its end.</summary>
/// <param name="Entries">Files and folders written (restic's <c>files_restored</c>).</param>
/// <param name="Bytes">Bytes written (restic's <c>bytes_restored</c>).</param>
public sealed record FileRestoreSummary(long TotalFiles, long Entries, long Bytes);

/// <summary>
/// The checks and arguments of <c>RestoreFiles</c> (07a-2, F21, F25; PROTOCOL.md, "Restauration de fichiers"). The
/// server names a job, a snapshot and paths of the snapshot; the agent alone decides where the files land: a new folder
/// under its local <c>restoreDirectory</c>, never in place (SECURITY.md S4).
/// </summary>
public static class FileRestoreCommands
{
    public const int MaxPaths = 100;

    /// <summary>
    /// Characters restic reads as a pattern in <c>--include</c> (and <c>\</c>, its escape): refused, so that a path is
    /// only ever itself (as in 07a-1, where a path is never a pattern).
    /// </summary>
    public static readonly char[] PatternCharacters = ['*', '?', '[', ']', '\\'];

    public static FileRestoreRequest? TryCreate(RestoreFiles message, out string error)
    {
        ArgumentNullException.ThrowIfNull(message);
        error = string.Empty;
        if (!Guid.TryParseExact(message.RestoreId, "D", out var restoreId) || restoreId == Guid.Empty
            || !Guid.TryParseExact(message.JobId, "D", out var jobId) || jobId == Guid.Empty)
        {
            error = "Invalid restore id or job id.";
            return null;
        }

        if (!SnapshotCommands.IsSnapshotId(message.SnapshotId))
        {
            error = "Invalid snapshot id.";
            return null;
        }

        if (message.Paths.Count > MaxPaths)
        {
            error = $"At most {MaxPaths} paths can be restored at once.";
            return null;
        }

        var paths = new List<string>(message.Paths.Count);
        foreach (var path in message.Paths)
        {
            if (!IsRestorablePath(path))
            {
                error = "Invalid path: an absolute path of the snapshot, other than /, without * ? [ ] or \\.";
                return null;
            }

            if (!paths.Contains(path, StringComparer.Ordinal))
            {
                paths.Add(path);
            }
        }

        return new FileRestoreRequest(restoreId, jobId, message.SnapshotId, paths);
    }

    /// <summary>A path of the snapshot's tree (07a-1 rules), not the root (an empty list says "everything"), never a pattern.</summary>
    public static bool IsRestorablePath(string? path) =>
        SnapshotCommands.IsTreePath(path) && path != "/" && path!.IndexOfAny(PatternCharacters) < 0;

    /// <summary>
    /// The folder of one restore: <c>&lt;restoreDirectory&gt;/&lt;yyyyMMdd-HHmmss UTC&gt;-&lt;first 8 hex digits of the
    /// restore id&gt;</c>, a name made by the agent from a time and a GUID only.
    /// </summary>
    public static string TargetDirectory(string restoreDirectory, DateTimeOffset at, Guid restoreId)
    {
        ArgumentNullException.ThrowIfNull(restoreDirectory);
        var name = at.UtcDateTime.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + restoreId.ToString("N")[..8];
        return Path.Combine(restoreDirectory, name);
    }

    /// <summary>
    /// <c>restic restore</c> after the global arguments (which carry <c>--json</c>): the new folder as target, one
    /// <c>--include</c> per path (a path starts with <c>/</c>, never read as an option), then <c>--</c> and the snapshot.
    /// Never <c>--overwrite</c> nor <c>--delete</c>: the target is new.
    /// </summary>
    public static List<string> RestoreArguments(FileRestoreRequest request, string targetDirectory)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(targetDirectory);
        List<string> arguments = ["restore", "--target", targetDirectory];
        foreach (var path in request.Paths)
        {
            arguments.Add("--include");
            arguments.Add(path);
        }

        arguments.Add("--");
        arguments.Add(request.SnapshotId);
        return arguments;
    }

    /// <summary>The <c>summary</c> line of <c>restic restore --json</c>; null for any other line.</summary>
    public static FileRestoreSummary? ParseSummary(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        var trimmed = line.Trim();
        if (!trimmed.StartsWith('{'))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(trimmed);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("message_type", out var type) || type.ValueKind != JsonValueKind.String
                || type.GetString() != "summary")
            {
                return null;
            }

            return new FileRestoreSummary(Number(root, "total_files"), Number(root, "files_restored"), Number(root, "bytes_restored"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>restic's last error line: the <c>message</c> of a JSON error, or the line itself.</summary>
    public static string? LastError(string standardError)
    {
        ArgumentNullException.ThrowIfNull(standardError);
        var line = standardError.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0);
        if (line is null || !line.StartsWith('{'))
        {
            return line;
        }

        try
        {
            using var document = JsonDocument.Parse(line);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String
                ? message.GetString()
                : line;
        }
        catch (JsonException)
        {
            return line;
        }
    }

    private static long Number(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) && number >= 0 ? number : 0;
}
