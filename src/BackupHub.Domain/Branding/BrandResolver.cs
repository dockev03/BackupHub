namespace BackupHub.Domain.Branding;

/// <summary>A set of brand values from one source (<c>database</c>, <c>directory</c>, <c>default</c>). Absent key: not set.</summary>
public sealed record BrandLayer(string Source, IReadOnlyDictionary<string, string> Values);

public sealed record ResolvedBrand(IReadOnlyDictionary<string, string> Values, IReadOnlyDictionary<string, string> Sources);

/// <summary>Layering rules of the brand: database overrides, then the mounted folder, then the embedded default.</summary>
public static class BrandResolver
{
    /// <summary>Takes each field from the first layer that sets it. The last layer must be complete.</summary>
    public static ResolvedBrand Resolve(IReadOnlyList<BrandLayer> layersHighToLow)
    {
        ArgumentNullException.ThrowIfNull(layersHighToLow);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var sources = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var field in BrandFields.All)
        {
            var layer = layersHighToLow.FirstOrDefault(l => l.Values.ContainsKey(field.Key))
                ?? throw new InvalidOperationException($"No brand layer sets '{field.Key}'.");
            values[field.Key] = layer.Values[field.Key];
            sources[field.Key] = layer.Source;
        }

        return new ResolvedBrand(values, sources);
    }

    /// <summary>Errors by key: unknown keys and invalid values. A null value means "inherit" and is always accepted.</summary>
    public static IReadOnlyDictionary<string, string> Validate(IReadOnlyDictionary<string, string?> submitted)
    {
        ArgumentNullException.ThrowIfNull(submitted);
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in submitted)
        {
            var field = BrandFields.Find(key);
            if (field is null)
            {
                errors[key] = "Unknown setting.";
            }
            else if (value is not null && field.Validate(value) is { } error)
            {
                errors[key] = error;
            }
        }

        return errors;
    }

    /// <summary>
    /// What to store as overrides: only the submitted values that differ from what the lower layers give.
    /// A value equal to the baseline stays inherited, so a later change of the mounted folder still applies.
    /// </summary>
    public static IReadOnlyDictionary<string, string> Diff(IReadOnlyDictionary<string, string?> submitted, IReadOnlyDictionary<string, string> baseline)
    {
        ArgumentNullException.ThrowIfNull(submitted);
        ArgumentNullException.ThrowIfNull(baseline);
        var overrides = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in submitted)
        {
            if (value is not null && (!baseline.TryGetValue(key, out var inherited) || !string.Equals(inherited, value, StringComparison.Ordinal)))
            {
                overrides[key] = value;
            }
        }

        return overrides;
    }
}
