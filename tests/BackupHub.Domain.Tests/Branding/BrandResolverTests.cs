using BackupHub.Domain.Branding;

namespace BackupHub.Domain.Tests.Branding;

public sealed class BrandResolverTests
{
    private static readonly IReadOnlyDictionary<string, string> Defaults = BrandFields.All.ToDictionary(f => f.Key, f => f.Key switch
    {
        "accent" or "accentSecondary" or "accentSoft" or "accentForeground" => "#112233",
        "radius" => "26px",
        "defaultLocale" => "fr",
        "defaultTheme" => "light",
        "supportLink" or "legalLink" or "documentationLink" or "supportEmail" or "tagline" or "footer" => string.Empty,
        _ => "Default " + f.Key,
    });

    private static BrandLayer Layer(string source, params (string Key, string Value)[] values) =>
        new(source, values.ToDictionary(v => v.Key, v => v.Value));

    [Fact]
    public void Resolve_TakesEachFieldFromTheFirstLayerThatSetsIt()
    {
        var resolved = BrandResolver.Resolve(
        [
            Layer("database", ("productName", "Acme")),
            Layer("directory", ("productName", "Folder"), ("accent", "#AABBCC")),
            new BrandLayer("default", Defaults),
        ]);

        resolved.Values["productName"].Should().Be("Acme");
        resolved.Sources["productName"].Should().Be("database");
        resolved.Values["accent"].Should().Be("#AABBCC");
        resolved.Sources["accent"].Should().Be("directory");
        resolved.Values["fontSans"].Should().Be("Default fontSans");
        resolved.Sources["fontSans"].Should().Be("default");
    }

    [Fact]
    public void Resolve_AnExplicitEmptyValueOverridesALowerLayer()
    {
        var resolved = BrandResolver.Resolve(
        [
            Layer("database", ("footer", string.Empty)),
            Layer("directory", ("footer", "From folder")),
            new BrandLayer("default", Defaults),
        ]);

        resolved.Values["footer"].Should().BeEmpty();
        resolved.Sources["footer"].Should().Be("database");
    }

    [Fact]
    public void Resolve_FailsWhenNoLayerIsComplete()
    {
        var act = () => BrandResolver.Resolve([Layer("database", ("productName", "Acme"))]);

        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Diff_KeepsOnlyWhatDiffersFromTheBaseline()
    {
        var submitted = new Dictionary<string, string?>
        {
            ["productName"] = "Acme",
            ["accent"] = "#112233",
            ["footer"] = null,
        };

        var diff = BrandResolver.Diff(submitted, Defaults);

        diff.Should().Equal(new Dictionary<string, string> { ["productName"] = "Acme" });
    }

    [Fact]
    public void Validate_ReportsUnknownKeys_AndInvalidValues_AndIgnoresNulls()
    {
        var errors = BrandResolver.Validate(new Dictionary<string, string?>
        {
            ["accent"] = "red",
            ["unknown"] = "x",
            ["productName"] = null,
            ["radius"] = "26px",
        });

        errors.Keys.Should().BeEquivalentTo("accent", "unknown");
    }

    [Fact]
    public void BrandJson_IsReadFieldByField_InvalidValuesAreDropped()
    {
        const string json = """
            {
              "productName": "Folder Brand",
              "tagline": 12,
              "defaultLocale": "xx",
              "logos": { "light": "mine.svg", "dark": "../etc/passwd", "icon": "i.png" },
              "theme": { "accent": "#010203", "radius": "999px", "fontSans": "Inter" },
              "links": { "support": "https://example.com", "legal": "javascript:x" },
              "supportEmail": "a@b.co"
            }
            """;

        var content = BrandJsonReader.Read(json);

        content.Values.Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["productName"] = "Folder Brand",
            ["accent"] = "#010203",
            ["fontSans"] = "Inter",
            ["supportLink"] = "https://example.com",
            ["supportEmail"] = "a@b.co",
        });
        content.Logos.Should().BeEquivalentTo(new Dictionary<BrandAssetSlot, string>
        {
            [BrandAssetSlot.Light] = "mine.svg",
            [BrandAssetSlot.Icon] = "i.png",
        });
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    [InlineData("\"text\"")]
    public void BrandJson_MalformedDocument_GivesAnEmptyContent(string json)
    {
        var content = BrandJsonReader.Read(json);

        content.Values.Should().BeEmpty();
        content.Logos.Should().BeEmpty();
    }

    [Fact]
    public void Document_IsBuiltFromCompleteValues()
    {
        var logos = new BrandLogos("a.svg", "b.svg", "c.png", "d.ico");

        var document = BrandDocument.From(Defaults, logos, "abc");

        document.ProductName.Should().Be("Default productName");
        document.Theme.Accent.Should().Be("#112233");
        document.Links.Support.Should().BeEmpty();
        document.Logos.Should().Be(logos);
        document.Version.Should().Be("abc");
    }

    [Theory]
    [InlineData("light", BrandAssetSlot.Light)]
    [InlineData("Dark", BrandAssetSlot.Dark)]
    [InlineData("icon", BrandAssetSlot.Icon)]
    [InlineData("favicon", BrandAssetSlot.Favicon)]
    public void Slots_AreParsedByName(string name, BrandAssetSlot expected)
    {
        BrandAssetSlots.TryParse(name, out var slot).Should().BeTrue();
        slot.Should().Be(expected);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("1")]
    [InlineData("big")]
    [InlineData("")]
    public void Slots_RefuseNumbersAndUnknownNames(string name)
    {
        BrandAssetSlots.TryParse(name, out _).Should().BeFalse();
    }
}
