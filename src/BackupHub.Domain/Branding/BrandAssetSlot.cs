namespace BackupHub.Domain.Branding;

/// <summary>The four brand images an administrator can replace (WHITE-LABEL.md).</summary>
public enum BrandAssetSlot
{
    Light,
    Dark,
    Icon,
    Favicon,
}

public static class BrandAssetSlots
{
    /// <summary>Parses a slot by name (<c>light</c>, <c>dark</c>, <c>icon</c>, <c>favicon</c>). Numbers are refused.</summary>
    public static bool TryParse(string? value, out BrandAssetSlot slot)
    {
        slot = default;
        if (string.IsNullOrEmpty(value) || char.IsDigit(value[0]))
        {
            return false;
        }

        return Enum.TryParse(value, ignoreCase: true, out slot) && Enum.IsDefined(slot);
    }

    /// <summary>Lower-case name used in URLs and JSON.</summary>
    public static string Name(this BrandAssetSlot slot) => slot.ToString().ToLowerInvariant();
}
