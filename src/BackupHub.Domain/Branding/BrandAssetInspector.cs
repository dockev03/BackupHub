using System.Xml;

namespace BackupHub.Domain.Branding;

public sealed record BrandAssetInspection(bool IsValid, string? ContentType, string? Extension, string? Error)
{
    public static BrandAssetInspection Valid(string contentType, string extension) => new(true, contentType, extension, null);

    public static BrandAssetInspection Invalid(string error) => new(false, null, null, error);
}

/// <summary>
/// Decides what an uploaded or mounted brand image really is, from its content and never from its name or declared
/// type (S13). SVG is accepted when it is a well-formed SVG document without DTD; it is then only ever shown through
/// <c>&lt;img&gt;</c> and served with <c>Content-Security-Policy: sandbox</c>, so a script in it cannot run.
/// </summary>
public static class BrandAssetInspector
{
    public const int DefaultMaxBytes = 512 * 1024;

    private const string SvgNamespace = "http://www.w3.org/2000/svg";

    public static BrandAssetInspection Inspect(byte[] data, int maxBytes)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Length == 0)
        {
            return BrandAssetInspection.Invalid("The file is empty.");
        }

        if (data.Length > maxBytes)
        {
            return BrandAssetInspection.Invalid($"The file is too large (maximum {maxBytes} bytes).");
        }

        if (data.AsSpan().StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]))
        {
            return BrandAssetInspection.Valid("image/png", "png");
        }

        if (data.Length >= 12 && data.AsSpan(0, 4).SequenceEqual("RIFF"u8) && data.AsSpan(8, 4).SequenceEqual("WEBP"u8))
        {
            return BrandAssetInspection.Valid("image/webp", "webp");
        }

        if (data.Length >= 6 && data.AsSpan().StartsWith((ReadOnlySpan<byte>)[0, 0, 1, 0]) && (data[4] | (data[5] << 8)) > 0)
        {
            return BrandAssetInspection.Valid("image/x-icon", "ico");
        }

        return IsSvg(data)
            ? BrandAssetInspection.Valid("image/svg+xml", "svg")
            : BrandAssetInspection.Invalid("Unsupported file: expected PNG, WebP, ICO or SVG.");
    }

    private static bool IsSvg(byte[] data)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersFromEntities = 0,
            MaxCharactersInDocument = 16 * 1024 * 1024,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
        };

        try
        {
            using var stream = new MemoryStream(data, writable: false);
            using var reader = XmlReader.Create(stream, settings);
            var rootSeen = false;
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.Element && !rootSeen)
                {
                    if (reader.LocalName != "svg" || reader.NamespaceURI != SvgNamespace)
                    {
                        return false;
                    }

                    rootSeen = true;
                }
            }

            // Reading to the end checks well-formedness (unclosed or mismatched tags throw).
            return rootSeen;
        }
        catch (XmlException)
        {
            return false;
        }
    }
}
