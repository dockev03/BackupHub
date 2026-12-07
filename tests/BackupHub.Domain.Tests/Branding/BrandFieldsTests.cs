using BackupHub.Domain.Branding;

namespace BackupHub.Domain.Tests.Branding;

public sealed class BrandFieldsTests
{
    [Theory]
    [InlineData("accent", "#F26A2E", true)]
    [InlineData("accent", "#f26a2e", true)]
    [InlineData("accent", "red", false)]
    [InlineData("accent", "#F26A2E\n", false)]
    [InlineData("accent", "#F26A2E; background: url(x)", false)]
    [InlineData("radius", "26px", true)]
    [InlineData("radius", "61px", false)]
    [InlineData("radius", "1em", false)]
    [InlineData("fontSans", "Plus Jakarta Sans", true)]
    [InlineData("fontSans", "Foo'; } body { x: y", false)]
    [InlineData("defaultLocale", "fr", true)]
    [InlineData("defaultLocale", "de", false)]
    [InlineData("defaultTheme", "dark", true)]
    [InlineData("defaultTheme", "auto", false)]
    [InlineData("productName", "Acme Backup", true)]
    [InlineData("productName", "", false)]
    [InlineData("productName", "   ", false)]
    [InlineData("productName", "<script>alert(1)</script>", false)]
    [InlineData("productName", "Acme\u0000", false)]
    [InlineData("tagline", "", true)]
    [InlineData("footer", "(c) Acme", true)]
    [InlineData("supportLink", "https://support.example.com/help", true)]
    [InlineData("supportLink", "", true)]
    [InlineData("supportLink", "javascript:alert(1)", false)]
    [InlineData("legalLink", "ftp://example.com", false)]
    [InlineData("supportEmail", "help@example.com", true)]
    [InlineData("supportEmail", "not-an-email", false)]
    [InlineData("supportEmail", "a@b.c\r\nBcc: x@y.z", false)]
    public void Validate_AppliesTheRuleOfEachField(string key, string value, bool valid)
    {
        var field = BrandFields.Find(key);

        field.Should().NotBeNull();
        (field!.Validate(value) is null).Should().Be(valid);
    }

    [Fact]
    public void TextFields_AreBounded()
    {
        BrandFields.Find("productName")!.Validate(new string('a', 60)).Should().BeNull();
        BrandFields.Find("productName")!.Validate(new string('a', 61)).Should().NotBeNull();
        BrandFields.Find("footer")!.Validate(new string('a', 201)).Should().NotBeNull();
    }

    [Theory]
    [InlineData("logo-light.svg", true)]
    [InlineData("custom.logo.png", true)]
    [InlineData("favicon.ICO", true)]
    [InlineData("../secret.png", false)]
    [InlineData("dir/logo.png", false)]
    [InlineData("logo.exe", false)]
    [InlineData("logo.svg\n", false)]
    [InlineData("", false)]
    public void IsAssetFileName_AcceptsOnlyPlainImageNames(string name, bool valid)
    {
        BrandFields.IsAssetFileName(name).Should().Be(valid);
    }

    [Fact]
    public void Find_IsExactAndKeysAreUnique()
    {
        BrandFields.Find("nope").Should().BeNull();
        BrandFields.All.Select(f => f.Key).Should().OnlyHaveUniqueItems();
    }
}
