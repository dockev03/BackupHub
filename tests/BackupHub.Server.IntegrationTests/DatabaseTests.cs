using System.Net;
using BackupHub.Infrastructure.Persistence;
using BackupHub.Server.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BackupHub.Server.IntegrationTests;

[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class DatabaseTests(PostgresFixture postgres)
{
    [Fact]
    public async Task Startup_AppliesAllMigrationsOnAnEmptyDatabase()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var client = factory.CreateClient();

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BackupHubDbContext>();
        var applied = await db.Database.GetAppliedMigrationsAsync(TestContext.Current.CancellationToken);
        var pending = await db.Database.GetPendingMigrationsAsync(TestContext.Current.CancellationToken);

        applied.Should().NotBeEmpty().And.Equal(db.Database.GetMigrations());
        pending.Should().BeEmpty();
    }

    [Fact]
    public async Task Startup_OnAnAlreadyMigratedDatabase_StartsNormally()
    {
        await using var first = await ServerFactory.CreateAsync(postgres);
        using (first.CreateClient())
        {
        }

        await using var second = await ServerFactory.CreateAsync(postgres, connectionString: first.ConnectionString);
        using var client = second.CreateClient();

        using var response = await client.GetAsync(new Uri("/health/ready", UriKind.Relative), TestContext.Current.CancellationToken);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }
}
