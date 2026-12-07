using System.Net;
using BackupHub.Server.IntegrationTests.Infrastructure;

namespace BackupHub.Server.IntegrationTests;

/// <summary>SECURITY.md S2 and S18: headers on every kind of response.</summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class SecurityHeadersTests(PostgresFixture postgres)
{
    public static TheoryData<string> Paths => ["/", "/agents", "/assets/index-abc123.js", "/api/v1/unknown", "/health/live"];

    [Theory]
    [MemberData(nameof(Paths))]
    public async Task EveryResponse_CarriesTheSecurityHeaders(string path)
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), TestContext.Current.CancellationToken);

        var headers = response.Headers;
        headers.GetValues("Content-Security-Policy").Single().Should()
            .Contain("default-src 'self'").And.Contain("script-src 'self'").And.Contain("frame-ancestors 'none'")
            .And.NotContain("unsafe-inline").And.NotContain("unsafe-eval");
        headers.GetValues("X-Content-Type-Options").Single().Should().Be("nosniff");
        headers.GetValues("Referrer-Policy").Single().Should().Be("no-referrer");
        headers.GetValues("X-Frame-Options").Single().Should().Be("DENY");
        headers.Contains("Server").Should().BeFalse();
    }

    [Fact]
    public async Task Hsts_IsNotSentWithTheSelfSignedCertificate()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(new Uri("/health/live", UriKind.Relative), TestContext.Current.CancellationToken);

        response.Headers.Contains("Strict-Transport-Security").Should().BeFalse();
    }

    [Fact]
    public async Task Hsts_IsSentOverHttpsWithAProvidedCertificate()
    {
        var (certPath, keyPath) = TestCertificates.WritePem("ui.example.test");
        await using var factory = await ServerFactory.CreateAsync(postgres, new Dictionary<string, string?>
        {
            ["BackupHub:Ui:Tls:CertificatePath"] = certPath,
            ["BackupHub:Ui:Tls:KeyPath"] = keyPath,
        });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(new Uri("/health/live", UriKind.Relative), TestContext.Current.CancellationToken);

        response.Headers.GetValues("Strict-Transport-Security").Single().Should().Be("max-age=31536000");
    }

    [Fact]
    public async Task Hsts_IsNeverSentOverPlainHttp()
    {
        var (certPath, keyPath) = TestCertificates.WritePem("ui.example.test");
        await using var factory = await ServerFactory.CreateAsync(postgres, new Dictionary<string, string?>
        {
            ["BackupHub:Ui:AllowInsecureHttp"] = "true",
            ["BackupHub:Ui:Tls:CertificatePath"] = certPath,
            ["BackupHub:Ui:Tls:KeyPath"] = keyPath,
        });
        factory.ClientOptions.BaseAddress = new Uri("http://localhost");
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(new Uri("/health/live", UriKind.Relative), TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.Contains("Strict-Transport-Security").Should().BeFalse();
    }
}
