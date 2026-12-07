using System.Reflection;
using System.Text;
using BackupHub.Domain.Branding;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BackupHub.Infrastructure.Branding;

/// <summary>A brand read from files: its text values, and the images it references that passed inspection.</summary>
internal sealed record BrandFileLayer(
    BrandFileContent Content,
    IReadOnlyDictionary<BrandAssetSlot, (string FileName, BrandAssetInspection Inspection, byte[] Data)> Assets);

/// <summary>The two file-based layers: the mounted folder and the default brand embedded in the assembly (branding/default).</summary>
internal sealed partial class BrandFileSources(
    IOptions<BrandingOptions> options,
    IHostEnvironment environment,
    ILogger<BrandFileSources> logger)
{
    private const string BrandJsonName = "brand.json";
    private const string EmbeddedPrefix = "branding/default/";

    private readonly Lazy<BrandFileLayer> _embedded = new(LoadEmbedded);

    /// <summary>The default brand. Always complete: it is the build's own <c>branding/default</c>.</summary>
    public BrandFileLayer Embedded => _embedded.Value;

    /// <summary>The mounted folder, or null when it does not exist or has no usable <c>brand.json</c>.</summary>
    public BrandFileLayer? LoadDirectory()
    {
        var directory = Path.GetFullPath(options.Value.Directory, environment.ContentRootPath);
        var jsonPath = Path.Combine(directory, BrandJsonName);
        if (!File.Exists(jsonPath))
        {
            return null;
        }

        var json = ReadLimited(jsonPath, BrandFields.BrandJsonMaxBytes);
        if (json is null)
        {
            LogBrandFileIgnored(BrandFields.BrandJsonMaxBytes);
            return null;
        }

        var content = BrandJsonReader.Read(Encoding.UTF8.GetString(json));
        var assets = new Dictionary<BrandAssetSlot, (string, BrandAssetInspection, byte[])>();
        foreach (var (slot, fileName) in content.Logos)
        {
            // The name already passed IsAssetFileName (no separator, no traversal); check the resolved path anyway.
            var path = Path.GetFullPath(Path.Combine(directory, fileName));
            if (!path.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                continue;
            }

            var data = ReadLimited(path, options.Value.MaxAssetBytes);
            var inspection = data is null ? null : BrandAssetInspector.Inspect(data, options.Value.MaxAssetBytes);
            if (data is null || inspection is not { IsValid: true })
            {
                LogAssetIgnored(slot.Name());
                continue;
            }

            assets[slot] = (fileName, inspection, data);
        }

        return new BrandFileLayer(content, assets);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The brand file in the mounted folder is unreadable or larger than {Max} bytes; it is ignored.")]
    private partial void LogBrandFileIgnored(int max);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The {Slot} image of the mounted brand is missing or invalid; the default one is used.")]
    private partial void LogAssetIgnored(string slot);

    private static BrandFileLayer LoadEmbedded()
    {
        var assembly = typeof(BrandFileSources).Assembly;
        var json = ReadResource(assembly, BrandJsonName);
        var content = BrandJsonReader.Read(Encoding.UTF8.GetString(json));
        var assets = new Dictionary<BrandAssetSlot, (string, BrandAssetInspection, byte[])>();
        foreach (var (slot, fileName) in content.Logos)
        {
            var data = ReadResource(assembly, fileName);
            var inspection = BrandAssetInspector.Inspect(data, int.MaxValue);
            if (!inspection.IsValid)
            {
                throw new InvalidOperationException($"The embedded default {slot.Name()} image is invalid: {inspection.Error}");
            }

            assets[slot] = (fileName, inspection, data);
        }

        if (BrandFields.All.Any(f => !content.Values.ContainsKey(f.Key)) || assets.Count != Enum.GetValues<BrandAssetSlot>().Length)
        {
            throw new InvalidOperationException("The embedded default brand (branding/default) is incomplete.");
        }

        return new BrandFileLayer(content, assets);
    }

    private static byte[] ReadResource(Assembly assembly, string name)
    {
        using var stream = assembly.GetManifestResourceStream(EmbeddedPrefix + name)
            ?? throw new InvalidOperationException($"Embedded brand resource '{name}' is missing.");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    /// <summary>Reads a file of at most <paramref name="maxBytes"/>; null when absent, unreadable or larger.</summary>
    private static byte[]? ReadLimited(string path, int maxBytes)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > maxBytes)
            {
                return null;
            }

            var data = new byte[(int)stream.Length];
            stream.ReadExactly(data);
            return data;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
