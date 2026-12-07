using System.Net;
using BackupHub.Server.IntegrationTests.Infrastructure;

namespace BackupHub.Server.IntegrationTests;

[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class HealthEndpointTests(PostgresFixture postgres)
{
    [Fact]
    public async Task Live_ReturnsOkWithoutDetails()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(new Uri("/health/live", UriKind.Relative), TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).Should().Be("Healthy");
    }

    [Fact]
    public async Task Ready_ReflectsDatabaseAvailability()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var client = factory.CreateClient();

        using (var ready = await client.GetAsync(new Uri("/health/ready", UriKind.Relative), TestContext.Current.CancellationToken))
        {
            ready.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        await postgres.DropDatabaseAsync(factory.ConnectionString, TestContext.Current.CancellationToken);

        using var notReady = await client.GetAsync(new Uri("/health/ready", UriKind.Relative), TestContext.Current.CancellationToken);
        notReady.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);

        using var stillLive = await client.GetAsync(new Uri("/health/live", UriKind.Relative), TestContext.Current.CancellationToken);
        stillLive.StatusCode.Should().Be(HttpStatusCode.OK);
    }
}
