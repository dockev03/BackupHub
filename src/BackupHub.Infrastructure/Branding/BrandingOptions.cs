using System.ComponentModel.DataAnnotations;

namespace BackupHub.Infrastructure.Branding;

/// <summary>Section <c>BackupHub:Branding</c>.</summary>
public sealed class BrandingOptions
{
    public const string SectionName = "BackupHub:Branding";

    /// <summary>Folder holding a <c>brand.json</c> and its images, mounted by the operator. Relative paths start at the content root. Missing folder: ignored.</summary>
    public string Directory { get; set; } = "branding";

    /// <summary>Largest accepted brand image (uploaded or mounted).</summary>
    [Range(1024, 5 * 1024 * 1024)]
    public int MaxAssetBytes { get; set; } = 512 * 1024;
}
