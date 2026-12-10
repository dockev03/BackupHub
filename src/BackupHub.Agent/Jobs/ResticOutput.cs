using System.Text.Json;

namespace BackupHub.Agent.Jobs;

/// <summary>A <c>status</c> message of <c>restic backup --json</c>: where the backup stands.</summary>
public sealed record ResticStatus(
    double PercentDone,
    long FilesDone,
    long TotalFiles,
    long BytesDone,
    long TotalBytes,
    long ErrorCount,
    long SecondsElapsed,
    long SecondsRemaining);

/// <summary>The <c>summary</c> message of <c>restic backup --json</c>, sent once at the end.</summary>
public sealed record ResticSummary(
    string? SnapshotId,
    long FilesNew,
    long FilesChanged,
    long FilesUnmodified,
    long DataAddedBytes,
    long TotalFilesProcessed,
    long TotalBytesProcessed,
    double TotalDurationSeconds);

/// <summary>
/// Reads the lines of <c>restic backup --json</c>. Only <c>status</c> and <c>summary</c> matter; any other line (other
/// message type, text, malformed JSON) is ignored: a parsing problem never fails a run. File names
/// (<c>current_files</c>) are not kept.
/// </summary>
public static class ResticOutput
{
    /// <returns>A <see cref="ResticStatus"/>, a <see cref="ResticSummary"/>, or null.</returns>
    public static object? Parse(string line)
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
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("message_type", out var type) || type.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            return type.GetString() switch
            {
                "status" => new ResticStatus(
                    Math.Clamp(Double(root, "percent_done"), 0, 1),
                    Long(root, "files_done"),
                    Long(root, "total_files"),
                    Long(root, "bytes_done"),
                    Long(root, "total_bytes"),
                    Long(root, "error_count"),
                    Long(root, "seconds_elapsed"),
                    Long(root, "seconds_remaining")),
                "summary" => new ResticSummary(
                    SnapshotId(root),
                    Long(root, "files_new"),
                    Long(root, "files_changed"),
                    Long(root, "files_unmodified"),
                    Long(root, "data_added"),
                    Long(root, "total_files_processed"),
                    Long(root, "total_bytes_processed"),
                    Math.Max(0, Double(root, "total_duration"))),
                _ => null,
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>A missing, negative or non-integer count reads as 0.</summary>
    private static long Long(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) && number >= 0 ? number : 0;

    private static double Double(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number) ? number : 0;

    /// <summary>A restic snapshot id is 64 hexadecimal characters; anything else is dropped.</summary>
    private static string? SnapshotId(JsonElement root) =>
        root.TryGetProperty("snapshot_id", out var value) && value.ValueKind == JsonValueKind.String
            && value.GetString() is { Length: 64 } id && id.All(char.IsAsciiHexDigitLower)
            ? id
            : null;
}
