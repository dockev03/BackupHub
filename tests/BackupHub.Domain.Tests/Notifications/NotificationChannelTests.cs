using BackupHub.Domain.Notifications;

namespace BackupHub.Domain.Tests.Notifications;

public sealed class NotificationChannelTests
{
    private static NotificationChannelInput Input(
        string? name = "Ops",
        string[]? recipients = null,
        string? chatId = null,
        string? url = null,
        string? token = null,
        bool? clearToken = null) =>
        new(null, name, true, recipients, chatId, url, token, clearToken);

    [Fact]
    public void AnEmailChannel_KeepsItsRecipients_WithoutDuplicates_AndNoSecret()
    {
        NotificationChannel.TryValidate(ChannelType.Email, Input(recipients: ["a@example.org", "A@example.org", " b@example.org "], url: "https://x.test"), null, out var name, out var settings, out var secrets, out var errors)
            .Should().BeTrue();

        errors.Should().BeEmpty();
        name.Should().Be("Ops");
        settings.Recipients.Should().Equal("a@example.org", "b@example.org");
        secrets.Url.Should().BeNull();
        secrets.Token.Should().BeNull();
    }

    [Fact]
    public void AnEmailChannel_RefusesAnAddressWithAName_AndMoreThanTenRecipients()
    {
        NotificationChannel.TryValidate(ChannelType.Email, Input(recipients: ["Ops <ops@example.org>"]), null, out _, out _, out _, out var errors).Should().BeFalse();
        errors.Should().ContainKey("recipients");

        var many = Enumerable.Range(0, 11).Select(i => $"r{i}@example.org").ToArray();
        NotificationChannel.TryValidate(ChannelType.Email, Input(recipients: many), null, out _, out _, out _, out errors).Should().BeFalse();
        errors.Should().ContainKey("recipients");
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("a\nb")]
    public void TheName_IsRequired_WithoutControlCharacters(string name)
    {
        NotificationChannel.TryValidate(ChannelType.Email, Input(name: name), null, out _, out _, out _, out var errors).Should().BeFalse();

        errors.Should().ContainKey("name");
    }

    [Theory]
    [InlineData(ChannelType.Webhook)]
    [InlineData(ChannelType.Discord)]
    [InlineData(ChannelType.Slack)]
    [InlineData(ChannelType.Ntfy)]
    [InlineData(ChannelType.UptimeKuma)]
    [InlineData(ChannelType.Healthchecks)]
    public void AnHttpChannel_NeedsAnHttpUrl(ChannelType type)
    {
        NotificationChannel.TryValidate(type, Input(url: "ftp://example.org/x"), null, out _, out _, out _, out var errors).Should().BeFalse();
        errors.Should().ContainKey("url");

        NotificationChannel.TryValidate(type, Input(url: "https://hooks.example.org/x"), null, out _, out var settings, out var secrets, out errors).Should().BeTrue();
        secrets.Url.Should().Be("https://hooks.example.org/x");
        settings.Recipients.Should().BeEmpty();
    }

    [Fact]
    public void OnlyNtfy_KeepsAToken()
    {
        NotificationChannel.TryValidate(ChannelType.Webhook, Input(url: "https://x.test/h", token: "tk_1"), null, out _, out _, out var webhook, out _).Should().BeTrue();
        webhook.Token.Should().BeNull();

        NotificationChannel.TryValidate(ChannelType.Ntfy, Input(url: "https://ntfy.test/topic", token: "tk_1"), null, out _, out _, out var ntfy, out _).Should().BeTrue();
        ntfy.Token.Should().Be("tk_1");

        NotificationChannel.TryValidate(ChannelType.Ntfy, Input(url: "https://ntfy.test/topic", token: "with space"), null, out _, out _, out _, out var errors).Should().BeFalse();
        errors.Should().ContainKey("token");
    }

    [Fact]
    public void Telegram_NeedsABotToken_AndAChatId()
    {
        NotificationChannel.TryValidate(ChannelType.Telegram, Input(token: "nope", chatId: "x y"), null, out _, out _, out _, out var errors).Should().BeFalse();
        errors.Should().ContainKeys("token", "chatId");

        NotificationChannel.TryValidate(ChannelType.Telegram, Input(token: "123456:ABCdefGHIjklMNOpqrSTUvwx-yz_0123", chatId: "-100123"), null, out _, out var settings, out var secrets, out errors)
            .Should().BeTrue();
        settings.ChatId.Should().Be("-100123");
        secrets.Url.Should().BeNull();

        NotificationChannel.TryValidate(ChannelType.Telegram, Input(token: "123456:ABCdefGHIjklMNOpqrSTUvwx-yz_0123", chatId: "@ops_channel"), null, out _, out _, out _, out _)
            .Should().BeTrue();
    }

    [Fact]
    public void OnAnUpdate_AnAbsentSecret_KeepsTheCurrentOne_AndClearTokenRemovesIt()
    {
        var current = new ChannelSecrets("https://ntfy.test/topic", "tk_1");

        NotificationChannel.TryValidate(ChannelType.Ntfy, Input(name: "Renamed"), current, out _, out _, out var kept, out _).Should().BeTrue();
        kept.Should().Be(current);

        NotificationChannel.TryValidate(ChannelType.Ntfy, Input(clearToken: true), current, out _, out _, out var cleared, out _).Should().BeTrue();
        cleared.Url.Should().Be("https://ntfy.test/topic");
        cleared.Token.Should().BeNull();
    }

    [Fact]
    public void TheSecrets_AreMaskedWhenPrinted()
    {
        new ChannelSecrets("https://hooks.example.org/secret-path", "tk_1").ToString().Should().NotContain("secret-path").And.NotContain("tk_1");
    }

    [Fact]
    public void TheShownHost_NeverCarriesThePath()
    {
        NotificationChannel.HostOf("https://user:pw@hooks.example.org/services/T0/B0/xyz").Should().Be("hooks.example.org");
    }

    [Theory]
    [InlineData("webhook", ChannelType.Webhook)]
    [InlineData("uptimeKuma", ChannelType.UptimeKuma)]
    [InlineData("healthchecks", ChannelType.Healthchecks)]
    public void TheTypeNames_RoundTrip(string name, ChannelType type)
    {
        NotificationChannel.TryParseType(name, out var parsed).Should().BeTrue();
        parsed.Should().Be(type);
        NotificationChannel.TypeName(type).Should().Be(name);
    }
}
