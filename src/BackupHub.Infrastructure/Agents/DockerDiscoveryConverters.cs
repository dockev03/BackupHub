using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace BackupHub.Infrastructure.Agents;

/// <summary>
/// Stores a list of discovery records (containers or projects of <c>DockerDiscovery</c>) as a JSON array in a
/// <c>jsonb</c> column: camelCase properties, engines as camelCase strings (<c>"postgreSql"</c>).
/// </summary>
internal sealed class DockerDiscoveryListConverter<T>() : ValueConverter<IReadOnlyList<T>, string>(
    items => ToJson(items),
    json => FromJson(json))
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
    };

    public static ValueComparer<IReadOnlyList<T>> Comparer { get; } = new(
        (left, right) => left!.SequenceEqual(right!),
        items => items.Aggregate(0, (hash, item) => HashCode.Combine(hash, item)),
        items => items.ToArray());

    internal static string ToJson(IReadOnlyList<T> items) => JsonSerializer.Serialize(items, Json);

    internal static IReadOnlyList<T> FromJson(string json) => JsonSerializer.Deserialize<T[]>(json, Json) ?? [];
}
