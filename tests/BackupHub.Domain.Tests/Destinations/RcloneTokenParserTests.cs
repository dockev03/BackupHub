using System.Text.Json;
using BackupHub.Domain.Destinations;

namespace BackupHub.Domain.Tests.Destinations;

public sealed class RcloneTokenParserTests
{
    private const string Token = """{"access_token":"ya29.a0","token_type":"Bearer","refresh_token":"1//0gRefresh","expiry":"2026-12-10T10:00:00.123456789Z"}""";

    private static readonly DateTimeOffset Now = new(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Parse_AJsonToken_ReadsEveryField()
    {
        RcloneTokenParser.TryParse(Token, Now, out var token, out var error).Should().BeTrue(error);

        token!.AccessToken.Should().Be("ya29.a0");
        token.TokenType.Should().Be("Bearer");
        token.RefreshToken.Should().Be("1//0gRefresh");
        token.Expiry.Should().Be(new DateTimeOffset(2026, 12, 10, 10, 0, 0, TimeSpan.Zero).AddTicks(1_234_568));
    }

    [Fact]
    public void Parse_TheWholeOutputOfRcloneAuthorize_FindsTheToken()
    {
        var output = $$"""
            2026/12/10 09:00:00 NOTICE: Make sure your Redirect URL is set to "http://127.0.0.1:53682/" in your custom config.
            2026/12/10 09:00:00 NOTICE: If your browser doesn't open automatically go to the following link: http://127.0.0.1:53682/auth?state=abc
            2026/12/10 09:00:12 NOTICE: Success!

            Paste the following into your remote machine --->
            {{Token}}
            <---End paste
            """;

        RcloneTokenParser.TryParse(output, Now, out var token, out var error).Should().BeTrue(error);

        token!.RefreshToken.Should().Be("1//0gRefresh");
    }

    [Fact]
    public void Parse_AMissingTokenType_DefaultsToBearer()
    {
        const string json = """{"access_token":"a","refresh_token":"r","expiry":"2026-12-10T10:00:00Z"}""";

        RcloneTokenParser.TryParse(json, Now, out var token, out _).Should().BeTrue();

        token!.TokenType.Should().Be("Bearer");
    }

    [Fact]
    public void Parse_NoAccessToken_ExpiresTheTokenSoThatRcloneRefreshesIt()
    {
        const string json = """{"refresh_token":"r"}""";

        RcloneTokenParser.TryParse(json, Now, out var token, out _).Should().BeTrue();

        token!.AccessToken.Should().BeEmpty();
        token.Expiry.Should().BeBefore(Now);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not json at all")]
    [InlineData("{ truncated")]
    [InlineData("""{"access_token":"a","token_type":"Bearer"}""")]
    [InlineData("""{"access_token":"a","refresh_token":""}""")]
    [InlineData("""{"access_token":"a","refresh_token":"  "}""")]
    [InlineData("""{"access_token":"a","refresh_token":7}""")]
    [InlineData("""{"access_token":"a","refresh_token":"r","expiry":"yesterday"}""")]
    [InlineData("""["a","b"]""")]
    [InlineData("""{"access_token":"a","refresh_token":"r","token_type":"Basic"}""")]
    public void Parse_AnInvalidToken_IsRefused(string? text)
    {
        RcloneTokenParser.TryParse(text, Now, out var token, out var error).Should().BeFalse();

        token.Should().BeNull();
        error.Should().NotBeEmpty();
    }

    [Fact]
    public void Parse_AnOversizedInput_IsRefused()
    {
        var huge = $$"""{"access_token":"{{new string('a', RcloneTokenParser.MaxInputLength)}}","refresh_token":"r"}""";

        RcloneTokenParser.TryParse(huge, Now, out _, out var error).Should().BeFalse();

        error.Should().Contain("too long");
    }

    [Fact]
    public void Parse_AControlCharacterInAValue_IsRefused()
    {
        const string json = "{\"access_token\":\"a\\nb\",\"refresh_token\":\"r\"}";

        RcloneTokenParser.TryParse(json, Now, out _, out _).Should().BeFalse();
    }

    [Fact]
    public void ToRcloneJson_ProducesTheFormatRcloneReads()
    {
        RcloneTokenParser.TryParse(Token, Now, out var token, out _).Should().BeTrue();

        using var document = JsonDocument.Parse(token!.ToRcloneJson());
        var root = document.RootElement;
        root.GetProperty("access_token").GetString().Should().Be("ya29.a0");
        root.GetProperty("token_type").GetString().Should().Be("Bearer");
        root.GetProperty("refresh_token").GetString().Should().Be("1//0gRefresh");
        DateTimeOffset.Parse(root.GetProperty("expiry").GetString()!, System.Globalization.CultureInfo.InvariantCulture)
            .Should().Be(token.Expiry);
    }

    [Fact]
    public void ToString_NeverShowsTheTokens()
    {
        RcloneTokenParser.TryParse(Token, Now, out var token, out _).Should().BeTrue();

        token!.ToString().Should().NotContain("ya29").And.NotContain("0gRefresh");
    }
}
