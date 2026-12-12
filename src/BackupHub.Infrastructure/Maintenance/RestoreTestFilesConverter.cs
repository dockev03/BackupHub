using System.Text.Json;
using System.Text.Json.Serialization;
using BackupHub.Domain.Maintenance;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace BackupHub.Infrastructure.Maintenance;

/// <summary>
/// Stores the report of a restore test as a JSON array in a <c>jsonb</c> column:
/// <c>[{"snapshotId":"...","path":"/srv/a","size":12,"result":"identical"}]</c>. The stored shape is plain, the result
/// a camelCase string.
/// </summary>
internal sealed class RestoreTestFilesConverter() : ValueConverter<List<RestoreTestFile>, string>(
    files => ToJson(files),
    json => FromJson(json))
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
    };

    public static ValueComparer<List<RestoreTestFile>> Comparer { get; } = new(
        (left, right) => left!.SequenceEqual(right!),
        files => files.Aggregate(0, (hash, file) => HashCode.Combine(hash, file)),
        files => files.ToList());

    internal static string ToJson(List<RestoreTestFile> files) => JsonSerializer.Serialize(files, Json);

    internal static List<RestoreTestFile> FromJson(string json) => JsonSerializer.Deserialize<List<RestoreTestFile>>(json, Json) ?? [];
}
