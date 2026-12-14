using System.Text.Json;
using System.Text.Json.Serialization;
using BackupHub.Domain.Jobs;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace BackupHub.Infrastructure.Jobs;

/// <summary>Stores the parameters and the definition of a job template as plain camelCase JSON in <c>jsonb</c> columns.</summary>
internal static class JobTemplateJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static ValueConverter<IReadOnlyList<TemplateParameter>, string> ParametersConverter() =>
        new(value => JsonSerializer.Serialize(value, Options), json => JsonSerializer.Deserialize<TemplateParameter[]>(json, Options) ?? Array.Empty<TemplateParameter>());

    public static ValueConverter<JobTemplateDefinition, string> DefinitionConverter() =>
        new(value => JsonSerializer.Serialize(value, Options), json => JsonSerializer.Deserialize<JobTemplateDefinition>(json, Options)!);

    public static ValueComparer<IReadOnlyList<TemplateParameter>> ParametersComparer() =>
        new((left, right) => left!.SequenceEqual(right!), value => value.Aggregate(0, (hash, p) => HashCode.Combine(hash, p)), value => value.ToArray());

    public static ValueComparer<JobTemplateDefinition> DefinitionComparer() =>
        new(
            (left, right) => JsonSerializer.Serialize(left, Options) == JsonSerializer.Serialize(right, Options),
            value => JsonSerializer.Serialize(value, Options).GetHashCode(StringComparison.Ordinal),
            value => JsonSerializer.Deserialize<JobTemplateDefinition>(JsonSerializer.Serialize(value, Options), Options)!);
}
