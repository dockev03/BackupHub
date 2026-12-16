using BackupHub.Infrastructure.Agents;
using BackupHub.Server.Agents;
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

        ShouldRefuseToStart(factory, "TrustedProxies");
    }

    [Theory]
    [InlineData("00:01:00")]
    [InlineData("2.00:00:00")]
    public async Task LostAfter_OutOfRange_PreventsStartup(string lostAfter)
    {
        await using var factory = await ServerFactory.CreateAsync(postgres, new Dictionary<string, string?>
        {
            ["BackupHub:Runs:LostAfter"] = lostAfter,
        });

        ShouldRefuseToStart(factory, "LostAfter");
    }

    /// <summary>
    /// The start fails on the validation of <paramref name="setting"/>. WebApplicationFactory's deferred host reads the
    /// services of the application's host while the application starts it on its own thread: when the failed start has
    /// already disposed that host, the deferred host throws ObjectDisposedException instead of the validation error,
    /// which the host has logged in any case.
    /// </summary>
    internal static void ShouldRefuseToStart(ServerFactory factory, string setting)
    {
        var start = () => factory.CreateClient();

        var thrown = start.Should().Throw<Exception>().Which;
        if (thrown is OptionsValidationException)
        {
            thrown.Message.Should().Contain(setting);
            return;
        }

        thrown.Should().BeOfType<ObjectDisposedException>();
        factory.Logs.AllMessages.Should().Contain(message =>
            message.StartsWith("Hosting failed to start", StringComparison.Ordinal)
            && message.Contains(nameof(OptionsValidationException), StringComparison.Ordinal)
            && message.Contains(setting, StringComparison.Ordinal));
    }

    private static AgentsOptionsValidator AgentsValidator() => new(Options.Create(new UiOptions()));

    [Fact]
    public void AgentsDefaults_AreValid()
    {
        AgentsValidator().Validate(null, new AgentsOptions()).Succeeded.Should().BeTrue();
    }

    [Theory]
    [InlineData(8443, "")]
    [InlineData(8080, "")]
    [InlineData(9443, "192.168.1.20, not a name")]
    public void InvalidAgentsOptions_AreRejected(int port, string names)
    {
        AgentsValidator().Validate(null, new AgentsOptions { Port = port, SubjectAltNames = names }).Failed.Should().BeTrue();
    }

    [Theory]
    [InlineData(30, 30)]
    [InlineData(10, 30)]
    public void RenewalWindow_NotShorterThanTheLifetime_IsRejected(int lifetimeDays, int windowDays)
    {
        var options = new AgentsOptions
        {
            CertificateLifetime = TimeSpan.FromDays(lifetimeDays),
            CertificateRenewalWindow = TimeSpan.FromDays(windowDays),
        };

        AgentsValidator().Validate(null, options).Failed.Should().BeTrue();
    }

    [Theory]
    [InlineData(30, 30)]
    [InlineData(60, 30)]
    public void OfflineDelay_NotLongerThanTheHeartbeatInterval_IsRejected(int heartbeatSeconds, int offlineSeconds)
    {
        var options = new AgentsOptions
        {
            HeartbeatInterval = TimeSpan.FromSeconds(heartbeatSeconds),
            OfflineAfter = TimeSpan.FromSeconds(offlineSeconds),
        };

        AgentsValidator().Validate(null, options).Failed.Should().BeTrue();
    }

    [Fact]
    public void AgentChannelNames_DefaultToThePublicHostAndLocalNames()
    {
        var settings = AgentChannelSetup.CreateSettings(
            new ServerOptions { PublicUrl = new Uri("https://backup.example.test:8443"), DataDirectory = "data" },
            new AgentsOptions(),
            "/srv",
            keyRing: null);

        settings.ChannelSubjectAltNames.Should().Equal("backup.example.test", "localhost", "127.0.0.1", "::1");
        settings.CaDirectory.Should().Be(Path.GetFullPath("data/ca", "/srv"));

        var configured = AgentChannelSetup.CreateSettings(new ServerOptions(), new AgentsOptions { SubjectAltNames = "192.168.1.20, nas.lan" }, "/srv", keyRing: null);
        configured.ChannelSubjectAltNames.Should().Equal("192.168.1.20", "nas.lan");
    }
}
