using System.Globalization;
using System.Text.Json;
using BackupHub.Domain.Jobs;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace BackupHub.Infrastructure.Jobs;

/// <summary>
/// Stores a job's <see cref="BandwidthLimit"/> as JSON in a <c>jsonb</c> column (null = unlimited). The stored shape is
/// plain (times as <c>HH:mm</c>, days as the mask), independent of the domain types.
/// </summary>
internal sealed class BandwidthLimitConverter() : ValueConverter<BandwidthLimit?, string?>(
    limit => ToJson(limit),
    json => FromJson(json))
{
    public static ValueComparer<BandwidthLimit?> Comparer { get; } = new(
        (left, right) => string.Equals(ToJson(left), ToJson(right), StringComparison.Ordinal),
        limit => ToJson(limit) == null ? 0 : ToJson(limit)!.GetHashCode(StringComparison.Ordinal),
        limit => FromJson(ToJson(limit)));

    internal static string? ToJson(BandwidthLimit? limit)
    {
        if (limit is null)
        {
            return null;
        }

        var stored = new Stored(
            limit.DefaultKiBPerSecond,
            limit.TimeZone,
            [.. limit.Windows.Select(w => new StoredWindow(
                w.Start.ToString("HH:mm", CultureInfo.InvariantCulture),
                w.End.ToString("HH:mm", CultureInfo.InvariantCulture),
                (int)w.Days,
                w.KiBPerSecond))]);
        return JsonSerializer.Serialize(stored);
    }

    internal static BandwidthLimit? FromJson(string? json)
    {
        if (string.IsNullOrEmpty(json))
        {
            return null;
        }

        var stored = JsonSerializer.Deserialize<Stored>(json)!;
        return BandwidthLimit.Restore(
            stored.Default,
            stored.TimeZone,
            [.. stored.Windows.Select(w => new BandwidthWindow(
                TimeOnly.ParseExact(w.Start, "HH:mm", CultureInfo.InvariantCulture),
                TimeOnly.ParseExact(w.End, "HH:mm", CultureInfo.InvariantCulture),
                (BandwidthDays)w.Days,
                w.Kib))]);
    }

    private sealed record Stored(int? Default, string TimeZone, List<StoredWindow> Windows);

    private sealed record StoredWindow(string Start, string End, int Days, int? Kib);
}
