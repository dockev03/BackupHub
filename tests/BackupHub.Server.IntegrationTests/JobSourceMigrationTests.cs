using BackupHub.Domain.Jobs;
using BackupHub.Infrastructure.Jobs;
using BackupHub.Infrastructure.Persistence;
using BackupHub.Infrastructure.Tenants;
using BackupHub.Server.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace BackupHub.Server.IntegrationTests;

/// <summary>Migration <c>TypedJobSources</c> (06a-1): the paths of existing jobs become typed path sources, in order.</summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class JobSourceMigrationTests(PostgresFixture postgres)
{
    private const string PreviousMigration = "20261211065010_AddEmailAlerts";
    private const string TypedMigration = "20261211080753_TypedJobSources";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ExistingPaths_BecomeTypedPathSources_InOrder_AndComeBackOnDowngrade()
    {
        var connectionString = await postgres.CreateDatabaseAsync(Ct);
        var jobId = Guid.NewGuid();
        var emptyId = Guid.NewGuid();
        await using (var db = NewContext(connectionString))
        {
            await db.GetService<IMigrator>().MigrateAsync(PreviousMigration, Ct);
            await InsertJobAsync(db, jobId, "Documents", ["/srv/b", "/srv/a", "/home/o'brien \"x\""]);
            await InsertJobAsync(db, emptyId, "Empty", []);
        }

        await using (var db = NewContext(connectionString))
        {
            await db.GetService<IMigrator>().MigrateAsync(TypedMigration, Ct);
            var json = await db.Database.SqlQuery<string>($"""SELECT "Sources"::text AS "Value" FROM "BackupJobs" WHERE "Id" = {jobId}""").SingleAsync(Ct);
            var sources = JsonSources(json);
            sources.Should().Equal(new PathSource("/srv/b"), new PathSource("/srv/a"), new PathSource("/home/o'brien \"x\""));
            JsonSources(await db.Database.SqlQuery<string>($"""SELECT "Sources"::text AS "Value" FROM "BackupJobs" WHERE "Id" = {emptyId}""").SingleAsync(Ct))
                .Should().BeEmpty();

            await db.GetService<IMigrator>().MigrateAsync(PreviousMigration, Ct);
            var paths = await db.Database.SqlQuery<string[]>($"""SELECT "Sources" AS "Value" FROM "BackupJobs" WHERE "Id" = {jobId}""").SingleAsync(Ct);
            paths.Should().Equal("/srv/b", "/srv/a", "/home/o'brien \"x\"");
        }
    }

    private static IReadOnlyList<JobSource> JsonSources(string json) =>
        JobSourcesConverter.FromJson(json);

    /// <summary>A job row as the previous schema had it; foreign keys are not checked (replica role) to keep it short.</summary>
    private static async Task InsertJobAsync(BackupHubDbContext db, Guid id, string name, string[] sources)
    {
        await db.Database.OpenConnectionAsync(Ct);
        await db.Database.ExecuteSqlRawAsync("SET session_replication_role = replica", Ct);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "BackupJobs" ("Id", "TenantId", "AgentId", "DestinationId", "Name", "Enabled", "Sources", "Excludes",
                "CatchUp", "ContinueOnPreHookFailure", "AlertOnFailure", "AlertOnLate", "AlertOnSuccess", "AlertRecipients",
                "KeepLast", "KeepDaily", "KeepWeekly", "KeepMonthly", "KeepYearly", "PruneMode", "Revision", "TimeZone",
                "CreatedAt", "UpdatedAt")
            VALUES ({id}, {Guid.NewGuid()}, {Guid.NewGuid()}, {Guid.NewGuid()}, {name}, true, {sources}, {Array.Empty<string>()},
                true, false, true, true, false, {Array.Empty<string>()},
                0, 0, 0, 0, 0, 'Weekly', 1, 'UTC', now(), now())
            """, Ct);
        await db.Database.ExecuteSqlRawAsync("SET session_replication_role = DEFAULT", Ct);
    }

    private static BackupHubDbContext NewContext(string connectionString)
    {
        var options = new DbContextOptionsBuilder<BackupHubDbContext>().UseNpgsql(connectionString).Options;
        return new BackupHubDbContext(options, new UnresolvedTenantContext());
    }
}
