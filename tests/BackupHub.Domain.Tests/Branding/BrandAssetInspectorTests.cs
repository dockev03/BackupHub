using System.Text;
using BackupHub.Domain.Branding;

namespace BackupHub.Domain.Tests.Branding;

public sealed class BrandAssetInspectorTests
{
    private const int Max = 4096;

    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0];
    private static readonly byte[] Ico = [0, 0, 1, 0, 1, 0, 16, 16, 0, 0, 1, 0, 32, 0];
    private static readonly byte[] Webp = [.. "RIFF"u8, 4, 0, 0, 0, .. "WEBP"u8, .. "VP8 "u8];

    private static byte[] Svg(string body, string root = "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 1 1\">") =>
        Encoding.UTF8.GetBytes($"{root}{body}</svg>");

    [Theory]
    [InlineData("png", "image/png")]
    [InlineData("ico", "image/x-icon")]
    [InlineData("webp", "image/webp")]
    public void Binary_ImagesAreRecognisedBySignature(string kind, string contentType)
    {
        var data = kind switch { "png" => Png, "ico" => Ico, _ => Webp };

        var result = BrandAssetInspector.Inspect(data, Max);

        result.IsValid.Should().BeTrue();
        result.ContentType.Should().Be(contentType);
        result.Extension.Should().Be(kind);
    }

    [Fact]
    public void Svg_IsAccepted_EvenWithAScript_BecauseItIsNeverExecuted()
    {
        // S13 answers with <img> + CSP sandbox, not with filtering: the script is inert, the file is still a valid SVG.
        var result = BrandAssetInspector.Inspect(Svg("<script>alert(1)</script>"), Max);

        result.IsValid.Should().BeTrue();
        result.ContentType.Should().Be("image/svg+xml");
        result.Extension.Should().Be("svg");
    }

    [Fact]
    public void Svg_WithABom_IsAccepted()
    {
        var data = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Svg(string.Empty)).ToArray();

        BrandAssetInspector.Inspect(data, Max).IsValid.Should().BeTrue();
    }

    [Fact]
    public void Svg_WithADoctype_IsRefused()
    {
        var xxe = "<!DOCTYPE svg [<!ENTITY x SYSTEM \"file:///etc/passwd\">]><svg xmlns=\"http://www.w3.org/2000/svg\">&x;</svg>";

        BrandAssetInspector.Inspect(Encoding.UTF8.GetBytes(xxe), Max).IsValid.Should().BeFalse();
    }

    [Fact]
    public void Svg_BillionLaughs_IsRefused()
    {
        var bomb = "<!DOCTYPE svg [<!ENTITY a \"aaaaaaaaaa\"><!ENTITY b \"&a;&a;&a;&a;&a;&a;&a;&a;\">]><svg xmlns=\"http://www.w3.org/2000/svg\">&b;</svg>";

        BrandAssetInspector.Inspect(Encoding.UTF8.GetBytes(bomb), Max).IsValid.Should().BeFalse();
    }

    [Theory]
    [InlineData("<html><body>hi</body></html>")]
    [InlineData("<svg xmlns=\"http://www.w3.org/1999/xhtml\"></svg>")]
    [InlineData("<svg xmlns=\"http://www.w3.org/2000/svg\"><g></svg>")]
    [InlineData("not xml at all")]
    [InlineData("")]
    public void NotAnSvg_IsRefused(string text)
    {
        BrandAssetInspector.Inspect(Encoding.UTF8.GetBytes(text), Max).IsValid.Should().BeFalse();
    }

    [Fact]
    public void ADocumentThatIsNotAnImage_IsRefusedWhateverItsName()
    {
        BrandAssetInspector.Inspect("MZ\u0090\u0000executable"u8.ToArray(), Max).IsValid.Should().BeFalse();
        BrandAssetInspector.Inspect([0x89, 0x50], Max).IsValid.Should().BeFalse("a truncated signature is not a PNG");
    }

    [Fact]
    public void ATooLargeFile_IsRefused()
    {
        var data = Png.Concat(new byte[Max]).ToArray();

        var result = BrandAssetInspector.Inspect(data, Max);

        result.IsValid.Should().BeFalse();
        result.Error.Should().Contain("large");
    }
}
