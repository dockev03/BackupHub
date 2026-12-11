using System.Text.Json;
using System.Text.Json.Serialization;
using BackupHub.Domain.Jobs;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace BackupHub.Infrastructure.Jobs;

/// <summary>
/// Stores a job's typed sources as a JSON array in a <c>jsonb</c> column: <c>[{"type":"path","path":"/srv"}]</c>, and
/// <c>{"type":"database","instanceId":...,"databases":[...]}</c> since 06a-3,
/// <c>{"type":"compose","project":...,"includeEnvFiles":true}</c> since 06c. The
/// stored shape is plain, independent of the domain types; the migration <c>TypedJobSources</c> wrote the paths of the
/// former <c>text[]</c> column in it.
/// </summary>
internal sealed class JobSourcesConverter() : ValueConverter<IReadOnlyList<JobSource>, string>(
    sources => ToJson(sources),
    json => FromJson(json))
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static ValueComparer<IReadOnlyList<JobSource>> Comparer { get; } = new(
        (left, right) => left!.SequenceEqual(right!),
        sources => sources.Aggregate(0, (hash, source) => HashCode.Combine(hash, source)),
        sources => sources.ToArray());

    internal static string ToJson(IReadOnlyList<JobSource> sources) =>
        JsonSerializer.Serialize(sources.Select(ToStored).ToArray(), Json);

    internal static IReadOnlyList<JobSource> FromJson(string json)
    {
        var stored = JsonSerializer.Deserialize<Stored[]>(json, Json) ?? [];
        return [.. stored.Select(FromStored)];
    }

    private static Stored ToStored(JobSource source) => source switch
    {
        PathSource path => new Stored(JobSource.PathType, path.Path),
        DatabaseSource database => new Stored(JobSource.DatabaseType, null, database.InstanceId, [.. database.Databases]),
        ComposeProjectSource compose => new Stored(JobSource.ComposeType, null, Project: compose.Project, IncludeEnvFiles: compose.IncludeEnvFiles),
        _ => throw new InvalidOperationException($"Source type {source.Type} cannot be stored."),
    };

    // Written by this class or the migration only: an unknown type is a corrupt row, not an input to validate.
    private static JobSource FromStored(Stored stored) => stored.Type switch
    {
        JobSource.PathType => new PathSource(stored.Path ?? throw new InvalidOperationException("A stored path source has no path.")),
        JobSource.DatabaseType => new DatabaseSource(
            stored.InstanceId ?? throw new InvalidOperationException("A stored database source has no instance."),
            stored.Databases ?? []),
        JobSource.ComposeType => new ComposeProjectSource(
            stored.Project ?? throw new InvalidOperationException("A stored Compose source has no project."),
            stored.IncludeEnvFiles ?? true),
        _ => throw new InvalidOperationException($"Unknown stored source type '{stored.Type}'."),
    };

    /// <summary><c>{"type":"database","instanceId":"...","databases":["app"]}</c> for a database source (06a-3).</summary>
    private sealed record Stored(
        string Type,
        string? Path,
        Guid? InstanceId = null,
        string[]? Databases = null,
        string? Project = null,
        bool? IncludeEnvFiles = null);
}
