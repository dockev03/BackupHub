using BackupHub.Server.Configuration;
using BackupHub.Server.IntegrationTests.Infrastructure;
using Microsoft.Extensions.Options;

namespace BackupHub.Server.IntegrationTests;

public sealed class OptionsValidationTests
{
    [Fact]
    public void Defaults_AreValid()
    {
        new UiOptionsValidator().Validate(null, new UiOptions()).Succeeded.Should().BeTrue();
        new ServerOptionsValidator().Validate(null, new ServerOptions()).Succeeded.Should().BeTrue();
    }

    public static TheoryData<UiOptions> InvalidUiOptions =>
    [
        new UiOptions { HttpsPort = null, HttpPort = null, AllowInsecureHttp = true },
        new UiOptions { HttpsPort = null },
        new UiOptions { AllowInsecureHttp = true, HttpPort = null },
        new UiOptions { HttpsPort = 9000, HttpPort = 9000 },
        new UiOptions { Tls = new UiTlsOptions { KeyPath = "/tls/key.pem" } },
        new UiOptions { Tls = new UiTlsOptions { SubjectAltNames = "192.168.1.10, not a name" } },
    ];

    [Theory]
    [MemberData(nameof(InvalidUiOptions))]
    public void InvalidUiOptions_AreRejected(UiOptions options)
    {
        new UiOptionsValidator().Validate(null, options).Failed.Should().BeTrue();
    }

    [Fact]
    public void HttpOnly_IsValidWhenExplicitlyAllowed()
    {
        var options = new UiOptions { HttpsPort = null, HttpPort = 8080, AllowInsecureHttp = true };

        new UiOptionsValidator().Validate(null, options).Succeeded.Should().BeTrue();
    }

    [Fact]
    public void SubjectAltNames_AcceptIpAddressesAndDnsNames()
    {
        var options = new UiOptions { Tls = new UiTlsOptions { SubjectAltNames = "192.168.1.10, fd00::1, nas.home.arpa" } };

        new UiOptionsValidator().Validate(null, options).Succeeded.Should().BeTrue();
    }

    [Theory]
    [InlineData("not-an-ip")]
    [InlineData("10.0.0.0/99")]
    public void InvalidTrustedProxies_AreRejected(string proxies)
    {
        new ServerOptionsValidator().Validate(null, new ServerOptions { TrustedProxies = proxies }).Failed.Should().BeTrue();
    }

    [Fact]
    public void NonHttpPublicUrl_IsRejected()
    {
        new ServerOptionsValidator().Validate(null, new ServerOptions { PublicUrl = new Uri("ftp://example.test") }).Failed.Should().BeTrue();
    }
}

/// <summary>The application refuses to start with an invalid configuration (ValidateOnStart).</summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class StartupValidationTests(PostgresFixture postgres)
{
    [Fact]
    public async Task InvalidConfiguration_PreventsStartup()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres, new Dictionary<string, string?>
        {
            ["BackupHub:TrustedProxies"] = "not-an-ip",
        });

        var start = () => factory.CreateClient();

        start.Should().Throw<OptionsValidationException>().WithMessage("*TrustedProxies*");
    }
}
