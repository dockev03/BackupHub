using BackupHub.Domain.Tenants;
using BackupHub.Infrastructure.Persistence;
using BackupHub.Infrastructure.Tenants;
using BackupHub.Server.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace BackupHub.Server.IntegrationTests;

/// <summary>
/// Migration <c>AddNotifications</c> (08a-1): the e-mail alerts of each job (F36) become three rules of the job on a
/// default e-mail channel, a lateness already reported stays reported, and the queued mails join the send log.
/// </summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class NotificationMigrationTests(PostgresFixture postgres)
{
    private const string PreviousMigration = "20261212134500_AddMaintenance";
    private const string NotificationsMigration = "20261213160319_AddNotifications";

    private const string MailModel = """{"jobName":"Watched","error":"boom"}""";

    private static readonly string[] MailRecipients = ["ops@example.test"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record RuleRow(Guid OwnerJobId, string Event, bool Enabled, string[] Recipients, bool NotifyRecovery, int CooldownMinutes, string JobIds);

    private sealed record DeliveryRow(Guid Id, string Event, string Status, string[] Recipients, string Items);

    [Fact]
    public async Task TheJobAlerts_BecomeRulesOfTheJob_AndTheQueuedMails_JoinTheSendLog()
    {
        var connectionString = await postgres.CreateDatabaseAsync(Ct);
        var tenantId = Tenant.DefaultId;
        var watched = Guid.NewGuid();
        var quiet = Guid.NewGuid();
        var queued = Guid.NewGuid();
        var recovered = Guid.NewGuid();
        await using (var db = NewContext(connectionString))
        {
            await db.GetService<IMigrator>().MigrateAsync(PreviousMigration, Ct);
            await db.Database.OpenConnectionAsync(Ct);
            await db.Database.ExecuteSqlRawAsync("SET session_replication_role = replica", Ct);
            await InsertJobAsync(db, tenantId, watched, "Watched", onFailure: true, onSuccess: true, onLate: true, ["ops@example.test"], lateNotified: true);
            await InsertJobAsync(db, tenantId, quiet, "Quiet", onFailure: false, onSuccess: false, onLate: false, [], lateNotified: true);
            await InsertMailAsync(db, tenantId, queued, "RunFailed", "Pending");
            await InsertMailAsync(db, tenantId, recovered, "JobRecovered", "Sent");
            await InsertMailAsync(db, tenantId, Guid.NewGuid(), "Test", "Sent");
            await db.Database.ExecuteSqlRawAsync("SET session_replication_role = DEFAULT", Ct);
        }

        await using (var db = NewContext(connectionString))
        {
            await db.GetService<IMigrator>().MigrateAsync(NotificationsMigration, Ct);

            var channels = await db.Database.SqlQuery<string>($"""
                SELECT "Type" || '/' || "Name" || '/' || "IsDefault"::text AS "Value" FROM "NotificationChannels" WHERE "TenantId" = {tenantId}
                """).ToListAsync(Ct);
            channels.Should().Equal("Email/E-mail/true");

            var rules = await db.Database.SqlQuery<RuleRow>($"""
                SELECT "OwnerJobId", "Event", "Enabled", "Recipients", "NotifyRecovery", "CooldownMinutes", "Filter"->>'jobIds' AS "JobIds"
                FROM "NotificationRules" WHERE "TenantId" = {tenantId}
                """).ToListAsync(Ct);
            rules.Should().HaveCount(6);
            rules.Where(r => r.OwnerJobId == watched).Should().AllSatisfy(r =>
            {
                r.Enabled.Should().BeTrue();
                r.Recipients.Should().Equal("ops@example.test");
                r.CooldownMinutes.Should().Be(0);
                r.JobIds.Should().Contain(watched.ToString());
            });
            rules.Where(r => r.OwnerJobId == quiet).Should().AllSatisfy(r => r.Enabled.Should().BeFalse());
            rules.Where(r => r.NotifyRecovery).Select(r => r.Event).Distinct().Should().BeEquivalentTo("RunFailed", "JobLate");

            // Only the lateness the job still watches stays open: its next success brings the recovery.
            var conditions = await db.Database.SqlQuery<string>($"""
                SELECT "SubjectKey" AS "Value" FROM "NotificationConditions" WHERE "TenantId" = {tenantId} AND "Event" = 'JobLate'
                """).ToListAsync(Ct);
            conditions.Should().Equal($"job:{watched:N}");

            var deliveries = await db.Database.SqlQuery<DeliveryRow>($"""
                SELECT "Id", "Event", "Status", "Recipients", "Items"::text AS "Items" FROM "NotificationDeliveries" WHERE "TenantId" = {tenantId}
                """).ToListAsync(Ct);
            deliveries.Select(d => d.Id).Should().BeEquivalentTo([queued, recovered]);
            var pending = deliveries.Single(d => d.Id == queued);
            pending.Event.Should().Be("RunFailed");
            pending.Status.Should().Be("Pending");
            pending.Recipients.Should().Equal("ops@example.test");
            pending.Items.Should().Contain("\"jobName\": \"Watched\"");
            var recovery = deliveries.Single(d => d.Id == recovered);
            recovery.Event.Should().Be("Recovered");
            recovery.Items.Should().Contain("\"recoveredFrom\": \"JobLate\"");

            var tables = await db.Database.SqlQuery<string>($"""
                SELECT table_name AS "Value" FROM information_schema.tables WHERE table_name = 'MailMessages'
                """).ToListAsync(Ct);
            tables.Should().BeEmpty();
        }
    }

    /// <summary>A job row as the previous schema had it; foreign keys are not checked (replica role) to keep it short.</summary>
    private static Task<int> InsertJobAsync(BackupHubDbContext db, Guid tenantId, Guid id, string name, bool onFailure, bool onSuccess, bool onLate, string[] recipients, bool lateNotified) =>
        db.Database.ExecuteSqlAsync($"""
            INSERT INTO "BackupJobs" ("Id", "TenantId", "AgentId", "DestinationId", "Name", "Enabled", "Sources", "Excludes",
                "CatchUp", "ContinueOnPreHookFailure", "AlertOnFailure", "AlertOnLate", "AlertOnSuccess", "AlertRecipients",
                "ConsistencyMaxStopSeconds", "KeepLast", "KeepDaily", "KeepWeekly", "KeepMonthly", "KeepYearly", "PruneMode",
                "RestoreTestEnabled", "RestoreTestIntervalDays", "RestoreTestSampleSize", "Revision", "TimeZone", "LateNotifiedAt",
                "CreatedAt", "UpdatedAt")
            VALUES ({id}, {tenantId}, {Guid.NewGuid()}, {Guid.NewGuid()}, {name}, true, '[]'::jsonb, {Array.Empty<string>()},
                true, false, {onFailure}, {onLate}, {onSuccess}, {recipients},
                0, 0, 0, 0, 0, 0, 'Weekly',
                false, 30, 5, 1, 'UTC', {(lateNotified ? DateTimeOffset.UtcNow : (DateTimeOffset?)null)},
                now(), now())
            """, Ct);

    private static Task<int> InsertMailAsync(BackupHubDbContext db, Guid tenantId, Guid id, string kind, string status) =>
        db.Database.ExecuteSqlAsync($"""
            INSERT INTO "MailMessages" ("Id", "TenantId", "Kind", "DedupKey", "Model", "Recipients", "Status", "Attempts", "NextAttemptAt", "CreatedAt")
            VALUES ({id}, {tenantId}, {kind}, {id.ToString()}, {MailModel}::jsonb, {MailRecipients},
                {status}, 0, now(), now())
            """, Ct);

    private static BackupHubDbContext NewContext(string connectionString)
    {
        var options = new DbContextOptionsBuilder<BackupHubDbContext>().UseNpgsql(connectionString).Options;
        return new BackupHubDbContext(options, new UnresolvedTenantContext());
    }
}
