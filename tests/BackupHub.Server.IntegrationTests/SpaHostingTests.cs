using System.Net;
using BackupHub.Server.IntegrationTests.Infrastructure;

namespace BackupHub.Server.IntegrationTests;

[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class SpaHostingTests(PostgresFixture postgres)
{
    [Theory]
    [InlineData("/")]
    [InlineData("/agents")]
    [InlineData("/settings/profile")]
    public async Task FrontRoutes_ServeIndexHtmlWithoutCaching(string path)
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("text/html");
        (await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).Should().Be(ServerFactory.IndexHtml);
        response.Headers.CacheControl!.NoCache.Should().BeTrue();
    }

    [Theory]
    [InlineData("/api/v1/unknown", "application/problem+json")]
    [InlineData("/api/whatever/deep", "application/problem+json")]
    public async Task UnknownApiRoutes_AreRealNotFound(string path, string mediaType)
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        response.Content.Headers.ContentType!.MediaType.Should().Be(mediaType);
    }

    [Fact]
    public async Task UnknownHealthRoute_IsNotFound()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(new Uri("/health/unknown", UriKind.Relative), TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task FingerprintedAssets_AreCachedImmutably()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(new Uri("/assets/index-abc123.js", UriKind.Relative), TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.ToString().Should().Contain("immutable");
    }

    [Fact]
    public async Task SvgFiles_AreSandboxed()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(new Uri("/logo.svg", UriKind.Relative), TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("image/svg+xml");
        response.Headers.GetValues("Content-Security-Policy").Single().Should().StartWith("sandbox;").And.Contain("default-src 'none'");
    }
}
