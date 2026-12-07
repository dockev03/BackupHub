using System.Text.Json;

namespace BackupHub.Domain.Branding;

/// <summary>What a <c>brand.json</c> contributes: valid text values and logo file names. Everything else is ignored.</summary>
public sealed record BrandFileContent(
    IReadOnlyDictionary<string, string> Values,
    IReadOnlyDictionary<BrandAssetSlot, string> Logos)
{
    public static BrandFileContent Empty { get; } = new(new Dictionary<string, string>(), new Dictionary<BrandAssetSlot, string>());
}

/// <summary>Reads an untrusted <c>brand.json</c> field by field: an invalid value is dropped, never an error (same as the front).</summary>
public static class BrandJsonReader
{
    public static BrandFileContent Read(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return BrandFileContent.Empty;
            }

            var root = document.RootElement;
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var field in BrandFields.All)
            {
                if (TryGetString(root, field.JsonPath, out var value) && field.Validate(value) is null)
                {
                    values[field.Key] = value;
                }
            }

            var logos = new Dictionary<BrandAssetSlot, string>();
            foreach (var slot in Enum.GetValues<BrandAssetSlot>())
            {
                if (TryGetString(root, ["logos", slot.Name()], out var file) && BrandFields.IsAssetFileName(file))
                {
                    logos[slot] = file;
                }
            }

            return new BrandFileContent(values, logos);
        }
        catch (JsonException)
        {
            return BrandFileContent.Empty;
        }
    }

    private static bool TryGetString(JsonElement element, IReadOnlyList<string> path, out string value)
    {
        value = string.Empty;
        foreach (var segment in path)
        {
            if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(segment, out element))
            {
                return false;
            }
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = element.GetString() ?? string.Empty;
        return true;
    }
}
