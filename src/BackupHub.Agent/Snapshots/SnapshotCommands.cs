using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using BackupHub.Agent.Databases;
using BackupHub.Agent.Docker;
using BackupHub.Agent.Jobs;
using BackupHub.Contracts.V1;

namespace BackupHub.Agent.Snapshots;

/// <summary>Which snapshots of a job <c>ListSnapshots</c> asks for, every part checked by the agent.</summary>
/// <param name="Instance">DATABASE only.</param>
/// <param name="Database">DATABASE only; null: every database of the instance.</param>
/// <param name="Project">COMPOSE only; null: every project.</param>
public sealed record SnapshotFilter(Guid JobId, SnapshotKind Kind, Guid? Instance, string? Database, string? Project)
{
    /// <summary>
    /// The value of restic's <c>--tag</c>: the job's tag, and the exact database or project tag when one is named
    /// (restic reads a comma as "and"). Built here from checked parts, never from text of the server.
    /// </summary>
    public string ResticTag => (Kind, Instance, Database, Project) switch
    {
        (SnapshotKind.Database, { } instance, { } database, _) => $"{BackupExecutor.JobTag(JobId)},{DumpCommands.DatabaseTag(instance, database)}",
        (SnapshotKind.Compose, _, _, { } project) => $"{BackupExecutor.JobTag(JobId)},{BackupExecutor.ComposeTag(project)}",
        _ => BackupExecutor.JobTag(JobId),
    };

    /// <summary>What restic cannot filter itself: the absence of a tag, or a tag prefix.</summary>
    public bool Matches(IReadOnlyCollection<string> tags)
    {
        ArgumentNullException.ThrowIfNull(tags);
        return Kind switch
        {
            SnapshotKind.Paths => !tags.Any(t => t.StartsWith(SnapshotCommands.DatabaseTagPrefix, StringComparison.Ordinal)
                || t.StartsWith(SnapshotCommands.ComposeTagPrefix, StringComparison.Ordinal)),
            SnapshotKind.Database => tags.Any(t => t.StartsWith($"{SnapshotCommands.DatabaseTagPrefix}{Instance:D}/", StringComparison.Ordinal)),
            SnapshotKind.Compose => tags.Any(t => t.StartsWith(SnapshotCommands.ComposeTagPrefix, StringComparison.Ordinal)),
            _ => true,
        };
    }
}

/// <summary>
/// The snapshot commands of 07a-1 (<c>ListSnapshots</c>, <c>ListSnapshotDirectory</c>, <c>DiffSnapshots</c>): checks of
/// what the server sends, restic's arguments, and the reading of restic's JSON. Metadata only (S4): names, sizes,
/// dates, never content.
/// </summary>
public static partial class SnapshotCommands
{
    public const string DatabaseTagPrefix = "bh-db:";

    public const string ComposeTagPrefix = "bh-compose:";

    /// <summary>Longest path inside a snapshot (as for the file browser).</summary>
    public const int PathMaxLength = 4096;

    public const int MaxSnapshots = 1000;

    public const int MaxPathsPerSnapshot = 64;

    public const int MaxTagsPerSnapshot = 16;

    public const int MaxChanges = 10_000;

    public const int DefaultPageSize = 200;

    public const int MaxPageSize = 500;

    /// <summary>The whole answer stays well under the 4 MB of a gRPC message.</summary>
    public const int ResultBudgetBytes = 3 * 1024 * 1024;

    /// <summary>A snapshot id, or its prefix as restic accepts it.</summary>
    public static bool IsSnapshotId(string? value) => value is not null && SnapshotId().IsMatch(value);

    /// <summary>
    /// A path of restic's tree: <c>/</c>, or absolute with <c>/</c> separators, without empty, <c>.</c> or <c>..</c>
    /// segment, trailing <c>/</c>, NUL character nor line break. restic matches it exactly, never as a pattern.
    /// </summary>
    public static bool IsTreePath(string? value)
    {
        if (value is null || value.Length is 0 or > PathMaxLength || value[0] != '/')
        {
            return false;
        }

        if (value == "/")
        {
            return true;
        }

        if (value.AsSpan().IndexOfAny('\0', '\n', '\r') >= 0)
        {
            return false;
        }

        foreach (var segment in value[1..].Split('/'))
        {
            if (segment is "" or "." or "..")
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The name part of a <c>bh-db</c> tag: database names, and <c>_all</c>, <c>main</c>, <c>_globals</c>.</summary>
    public static bool IsTagDatabase(string? value) => value is not null && TagDatabase().IsMatch(value);

    public static SnapshotFilter? TryCreateFilter(ListSnapshots message, out string error)
    {
        ArgumentNullException.ThrowIfNull(message);
        error = string.Empty;
        if (!Guid.TryParseExact(message.JobId, "D", out var jobId))
        {
            error = "Invalid job id.";
            return null;
        }

        var hasInstance = message.InstanceId.Length > 0;
        var hasDatabase = message.Database.Length > 0;
        var hasProject = message.Project.Length > 0;
        switch (message.Kind)
        {
            case SnapshotKind.Unspecified or SnapshotKind.Paths when !hasInstance && !hasDatabase && !hasProject:
                return new SnapshotFilter(jobId, message.Kind, null, null, null);
            case SnapshotKind.Database when !hasProject && Guid.TryParseExact(message.InstanceId, "D", out var instance)
                && (!hasDatabase || IsTagDatabase(message.Database)):
                return new SnapshotFilter(jobId, message.Kind, instance, hasDatabase ? message.Database : null, null);
            case SnapshotKind.Compose when !hasInstance && !hasDatabase && (!hasProject || DockerNames.IsComposeProject(message.Project)):
                return new SnapshotFilter(jobId, message.Kind, null, null, hasProject ? message.Project : null);
            default:
                error = "Invalid snapshot filter.";
                return null;
        }
    }

    /// <summary><c>restic snapshots</c> of the job, after the global arguments (which carry <c>--json</c>).</summary>
    public static List<string> SnapshotsArguments(SnapshotFilter filter)
    {
        ArgumentNullException.ThrowIfNull(filter);
        return ["--no-lock", "snapshots", "--tag", filter.ResticTag];
    }

    /// <summary><c>restic snapshots</c> of explicit ids: restic refuses a tag filter with ids, the agent checks the tags.</summary>
    public static List<string> SnapshotsByIdArguments(params string[] snapshotIds) => ["--no-lock", "snapshots", "--", .. snapshotIds];

    /// <summary><c>restic ls</c> of one level: a directory given without <c>--recursive</c> lists its children only.</summary>
    public static List<string> LsArguments(string snapshotId, string path) => ["--no-lock", "ls", "--", snapshotId, path];

    public static List<string> DiffArguments(string fromSnapshotId, string toSnapshotId) => ["--no-lock", "diff", "--", fromSnapshotId, toSnapshotId];

    /// <summary>True when restic said the snapshot does not exist.</summary>
    public static bool IsSnapshotMissing(string standardError) =>
        standardError.Contains("no matching ID found", StringComparison.Ordinal)
        || standardError.Contains("no snapshot found", StringComparison.Ordinal);

    /// <summary>True when restic found several snapshots for a short id.</summary>
    public static bool IsSnapshotAmbiguous(string standardError) =>
        standardError.Contains("multiple IDs with prefix", StringComparison.Ordinal)
        || standardError.Contains("prefix is ambiguous", StringComparison.Ordinal);

    /// <summary>
    /// <c>restic snapshots --json</c>: one JSON array. Kept when the filter matches, newest first, within the bounds;
    /// null when the output cannot be read.
    /// </summary>
    public static SnapshotList? ParseSnapshots(string output, SnapshotFilter? filter)
    {
        ArgumentNullException.ThrowIfNull(output);
        List<SnapshotInfo> snapshots;
        try
        {
            using var document = JsonDocument.Parse(output.Trim());
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            snapshots = [];
            foreach (var element in document.RootElement.EnumerateArray())
            {
                if (ToSnapshot(element) is { } snapshot && (filter is null || filter.Matches(snapshot.Tags)))
                {
                    snapshots.Add(snapshot);
                }
            }
        }
        catch (JsonException)
        {
            return null;
        }

        var list = new SnapshotList();
        var size = 0;
        foreach (var snapshot in snapshots.OrderByDescending(s => s.TimeUnixMs).ThenBy(s => s.Id, StringComparer.Ordinal))
        {
            size += snapshot.CalculateSize() + 8;
            if (list.Snapshots.Count == MaxSnapshots || size > ResultBudgetBytes)
            {
                list.Truncated = true;
                break;
            }

            list.Snapshots.Add(snapshot);
        }

        return list;
    }

    /// <summary>One snapshot of restic's JSON (the array of <c>snapshots</c>, the first line of <c>ls</c>); null when unusable.</summary>
    public static SnapshotInfo? ToSnapshot(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object
            || String(element, "id") is not { } id || !FullSnapshotId().IsMatch(id)
            || String(element, "time") is not { } time
            || !DateTimeOffset.TryParse(time, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var started))
        {
            return null;
        }

        var snapshot = new SnapshotInfo
        {
            Id = id,
            TimeUnixMs = started.ToUnixTimeMilliseconds(),
            Hostname = Bounded(String(element, "hostname"), 255),
            Parent = String(element, "parent") is { } parent && FullSnapshotId().IsMatch(parent) ? parent : string.Empty,
        };
        snapshot.Paths.AddRange(Strings(element, "paths").Where(p => p.Length <= PathMaxLength).Take(MaxPathsPerSnapshot));
        snapshot.Tags.AddRange(Strings(element, "tags").Where(t => t.Length <= 255).Take(MaxTagsPerSnapshot));
        if (element.TryGetProperty("summary", out var summary) && summary.ValueKind == JsonValueKind.Object)
        {
            if (Number(summary, "total_files_processed") is { } files)
            {
                snapshot.TotalFilesProcessed = files;
            }

            if (Number(summary, "total_bytes_processed") is { } bytes)
            {
                snapshot.TotalBytesProcessed = bytes;
            }

            if (Number(summary, "data_added") is { } added)
            {
                snapshot.DataAddedBytes = added;
            }
        }

        return snapshot;
    }

    /// <summary>One <c>node</c> line of <c>restic ls --json</c>; null for another line or an unusable node.</summary>
    public static SnapshotNode? ParseNode(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        if (!line.StartsWith('{'))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || String(root, "struct_type") != "node"
                || String(root, "name") is not { Length: > 0 } name || name.AsSpan().IndexOfAny('\0', '/') >= 0
                || String(root, "path") is not { Length: > 0 } path)
            {
                return null;
            }

            var type = String(root, "type") switch
            {
                "file" => FsEntryType.File,
                "dir" => FsEntryType.Directory,
                "symlink" => FsEntryType.Symlink,
                _ => FsEntryType.Other,
            };
            var modified = String(root, "mtime") is { } mtime
                && DateTimeOffset.TryParse(mtime, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
                && parsed.ToUnixTimeMilliseconds() > 0
                    ? parsed.ToUnixTimeMilliseconds()
                    : 0;
            var size = type == FsEntryType.File && Number(root, "size") is { } bytes and >= 0 ? bytes : 0;
            return new SnapshotNode(path, new FsEntry { Name = name, Type = type, SizeBytes = size, ModifiedUnixMs = modified, Readable = true });
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The <c>snapshot</c> line that opens <c>restic ls --json</c>; null for another line.</summary>
    public static SnapshotInfo? ParseSnapshotLine(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        if (!line.StartsWith('{'))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object && String(root, "struct_type") == "snapshot" ? ToSnapshot(root) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The parent of a tree path; the root has none.</summary>
    public static string? ParentOf(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path == "/")
        {
            return null;
        }

        var slash = path.LastIndexOf('/');
        return slash <= 0 ? "/" : path[..slash];
    }

    /// <summary>Adds one line of <c>restic diff --json</c> to <paramref name="diff"/>: a change, or the statistics.</summary>
    /// <returns>True when the line was the statistics.</returns>
    public static bool AddDiffLine(string line, SnapshotDiff diff, ref int size)
    {
        ArgumentNullException.ThrowIfNull(line);
        ArgumentNullException.ThrowIfNull(diff);
        if (!line.StartsWith('{'))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            switch (String(root, "message_type"))
            {
                case "change":
                    AddChange(root, diff, ref size);
                    return false;
                case "statistics":
                    diff.ChangedFiles = Number(root, "changed_files") ?? 0;
                    if (root.TryGetProperty("added", out var added) && added.ValueKind == JsonValueKind.Object)
                    {
                        diff.AddedFiles = Number(added, "files") ?? 0;
                        diff.AddedDirs = Number(added, "dirs") ?? 0;
                        diff.AddedOthers = Number(added, "others") ?? 0;
                        diff.AddedBytes = Number(added, "bytes") ?? 0;
                    }

                    if (root.TryGetProperty("removed", out var removed) && removed.ValueKind == JsonValueKind.Object)
                    {
                        diff.RemovedFiles = Number(removed, "files") ?? 0;
                        diff.RemovedDirs = Number(removed, "dirs") ?? 0;
                        diff.RemovedOthers = Number(removed, "others") ?? 0;
                        diff.RemovedBytes = Number(removed, "bytes") ?? 0;
                    }

                    return true;
                default:
                    return false;
            }
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static void AddChange(JsonElement root, SnapshotDiff diff, ref int size)
    {
        var kind = String(root, "modifier") switch
        {
            "+" => SnapshotChangeKind.Added,
            "-" => SnapshotChangeKind.Removed,
            "M" => SnapshotChangeKind.Modified,
            "T" => SnapshotChangeKind.TypeChanged,
            "U" => SnapshotChangeKind.Metadata,
            _ => SnapshotChangeKind.Unspecified,
        };
        if (kind == SnapshotChangeKind.Unspecified || String(root, "path") is not { Length: > 0 and <= PathMaxLength } path
            || path.Contains('\0', StringComparison.Ordinal))
        {
            return;
        }

        if (diff.Truncated)
        {
            return;
        }

        var change = new SnapshotChange { Path = path, Kind = kind };
        size += change.CalculateSize() + 8;
        if (diff.Changes.Count == MaxChanges || size > ResultBudgetBytes)
        {
            diff.Truncated = true;
            return;
        }

        diff.Changes.Add(change);
    }

    private static string? String(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long? Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;

    private static List<string> Strings(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!).Where(s => !s.Contains('\0', StringComparison.Ordinal)).ToList()
            : [];

    private static string Bounded(string? value, int length) =>
        value is null || value.Contains('\0', StringComparison.Ordinal) ? string.Empty : value.Length <= length ? value : value[..length];

    [GeneratedRegex(@"\A[0-9a-f]{8,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex SnapshotId();

    [GeneratedRegex(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex FullSnapshotId();

    [GeneratedRegex(@"\A[A-Za-z0-9_$][A-Za-z0-9_$-]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex TagDatabase();
}

/// <summary>A node of <c>restic ls</c>: its full path in the tree, and its metadata as the file browser sends them.</summary>
public sealed record SnapshotNode(string Path, FsEntry Entry);
