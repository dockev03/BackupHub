using System.Net;
using BackupHub.Application.Alerts;
using BackupHub.Application.Dashboard;
using BackupHub.Domain.Jobs;
using BackupHub.Domain.Security;
using BackupHub.Infrastructure.Persistence;
using BackupHub.Server.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static BackupHub.Server.IntegrationTests.Infrastructure.JobTestKit;

namespace BackupHub.Server.IntegrationTests;

/// <summary>
/// Phase 05, sub-step 05c: the dashboard is exact on a fixed data set. Runs, measures and agents are written for a
/// chosen moment, so every figure (KPI, health, things to watch, space, volume, planned runs) can be checked to the unit.
/// </summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class DashboardTests(PostgresFixture postgres)
{
    /// <summary>The moment the data set is built around.</summary>
    private static readonly DateTimeOffset T0 = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);

    private static readonly object[] DocsSource = Paths("/srv/docs");
    private static readonly string Snapshot = new('e', 64);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record Data(ServerFactory Factory, ApiClient Admin, EnrolledTestAgent LinuxEnrollment, Guid DocsJob, Guid OnDemandJob, Guid LateJob, Guid Destination, Guid LinuxAgent, Guid WindowsAgent) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Admin.Dispose();
            await Factory.DisposeAsync();
        }
    }

    private static async Task<Guid> JobAsync(ApiClient admin, Guid agent, Guid destination, string name, object? schedule, string root)
    {
        using var response = await admin.PostAsync("/api/v1/jobs", new { agentId = agent, destinationId = destination, name, sources = Paths(root), schedule });
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await JsonOf(response)).GetProperty("job").GetProperty("id").GetGuid();
    }

    private async Task<Data> BuildAsync()
    {
        var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        var linux = await AgentAsync(factory, hostname: "vps-01");
        var windows = await AgentAsync(factory, os: "windows", roots: [@"C:\Data"], hostname: "pc-02");
        var destination = await DestinationAsync(admin, name: "Drive");
        var hourly = new { cron = "0 * * * *", timeZone = "UTC" };
        var docs = await JobAsync(admin, linux.AgentId, destination, "Docs", hourly, "/srv/docs");
        var late = await JobAsync(admin, linux.AgentId, destination, "Late", hourly, "/srv/late");
        var onDemand = await JobAsync(admin, windows.AgentId, destination, "Backups", null, @"C:\Data\Files");
        foreach (var (agentId, name) in new[] { (linux.AgentId, "shop"), (linux.AgentId, "crm"), (windows.AgentId, "erp") })
        {
            using var instance = await admin.PostAsync("/api/v1/databases", new { agentId, name, engine = "mariadb", mode = "local" });
            instance.StatusCode.Should().Be(HttpStatusCode.Created, await instance.Content.ReadAsStringAsync(Ct));
        }

        await using var scope = TestTenants.Scope(factory);
        var db = scope.ServiceProvider.GetRequiredService<BackupHubDbContext>();
        var agents = await db.Agents.AsNoTracking().ToListAsync(Ct);
        var linuxId = agents.Single(a => a.Name == "vps-01").Id;
        var windowsId = agents.Single(a => a.Name == "pc-02").Id;

        JobRun Ok(Guid job, Guid agent, DateTimeOffset finished, long added) => JobRun.Ended(
            Guid.CreateVersion7(), job, agent, RunTrigger.Scheduled, RunStatus.Succeeded, finished,
            RunSummary.TryCreate(Snapshot, 1, 0, 0, added, added * 10, 60_000), null, finished);
        JobRun Ko(Guid job, Guid agent, DateTimeOffset finished) => JobRun.Ended(
            Guid.CreateVersion7(), job, agent, RunTrigger.Scheduled, RunStatus.Failed, finished, null, "Source is missing", finished);

        db.JobRuns.AddRange(
            Ok(docs, linuxId, T0.AddHours(-2), 1000),
            Ok(docs, linuxId, T0.AddHours(-26), 3000),
            Ko(docs, linuxId, T0.AddHours(-5)),
            Ko(onDemand, windowsId, T0.AddHours(-3)),
            Ok(late, linuxId, T0.AddHours(-30), 500),
            Ok(late, linuxId, T0.AddDays(-10), 7000));

        // The only repository (Linux agent on the drive): 10 000 bytes now, 8 000 eight days ago, and an account at 90 %.
        var repository = await db.Repositories.AsNoTracking().SingleAsync(r => r.AgentId == linuxId, Ct);
        db.RepositoryStats.AddRange(
            RepositoryStats.TryCreate(Guid.CreateVersion7(), repository.Id, T0.AddDays(-8), 8_000, 8_000, 3, null, null, null, null)!,
            RepositoryStats.TryCreate(Guid.CreateVersion7(), repository.Id, T0.AddHours(-1), 10_000, 12_000, 5, 1_000_000, 900_000, 100_000, 0)!);
        await db.SaveChangesAsync(Ct);
        return new Data(factory, admin, linux, docs, onDemand, late, destination, linuxId, windowsId);
    }

    private static async Task<DashboardDto> DashboardAsync(Data data)
    {
        await using var scope = TestTenants.Scope(data.Factory);
        return await scope.ServiceProvider.GetRequiredService<IDashboard>().GetAsync(T0, Ct);
    }

    [Fact]
    public async Task TheKpis_AndTheHealth_AreExact()
    {
        await using var data = await BuildAsync();
        // The Linux agent is connected, the Windows one is not.
        await using var agent = await FakeAgent.ConnectAsync(data.Factory, data.LinuxEnrollment);

        var dashboard = await DashboardAsync(data);

        dashboard.Kpis.AgentsTotal.Should().Be(2);
        dashboard.Kpis.AgentsOnline.Should().Be(1);
        dashboard.Kpis.Backups24h.Should().Be(1);
        dashboard.Kpis.Backups24hPrevious.Should().Be(2);
        dashboard.Kpis.Failures24h.Should().Be(2);
        dashboard.Kpis.Failures24hPrevious.Should().Be(0);
        dashboard.Kpis.ProtectedBytes.Should().Be(10_000);
        dashboard.Kpis.ProtectedBytes7dAgo.Should().Be(8_000);

        dashboard.Health.Succeeded7d.Should().Be(3);
        dashboard.Health.Failed7d.Should().Be(2);
        dashboard.Health.SuccessRate7d.Should().Be(60.0);
        dashboard.Health.Platforms.Should().BeEquivalentTo(
            [new PlatformCountDto("linux", 1, 1), new PlatformCountDto("windows", 1, 0)],
            options => options.WithStrictOrdering());
        // Three instances (two on the connected Linux agent, one on the Windows agent that is offline).
        dashboard.Health.Databases.Should().Be(new DatabaseCountDto(3, 2));
        dashboard.Health.LastFailure.Should().NotBeNull();
        dashboard.Health.LastFailure!.JobName.Should().Be("Backups");
        dashboard.Health.LastFailure.AgentName.Should().Be("pc-02");
        dashboard.Health.LastFailure.At.Should().Be(T0.AddHours(-3));
        dashboard.Health.LastFailure.Message.Should().Be("Source is missing");
        dashboard.RunningRuns.Should().Be(0);
    }

    [Fact]
    public async Task WhatToWatch_ListsTheFailedLateAndOfflineJobsAndAgents_WorstFirst()
    {
        await using var data = await BuildAsync();

        var dashboard = await DashboardAsync(data);

        dashboard.Attention.Select(a => (a.Kind, a.Severity, a.Name)).Should().Equal(
            ("jobFailed", "danger", "Backups"),
            ("agentOffline", "warning", "pc-02"),
            ("agentOffline", "warning", "vps-01"),
            ("jobLate", "warning", "Late"),
            ("quotaWarning", "warning", "Drive"));
        var late = dashboard.Attention.Single(a => a.Kind == "jobLate");
        late.Since.Should().Be(T0.AddHours(-30));
        late.JobId.Should().Be(data.LateJob);
        dashboard.Attention.Single(a => a.Kind == "quotaWarning").Percent.Should().Be(90);
        // Docs: its last run succeeded and it is within two periods: nothing to say.
        dashboard.Attention.Should().NotContain(a => a.Name == "Docs");
    }

    [Fact]
    public async Task TheSpace_TheVolume_AndThePlannedRuns_AreExact()
    {
        await using var data = await BuildAsync();

        var dashboard = await DashboardAsync(data);

        var drive = dashboard.Storage.Destinations.Single();
        drive.StoredBytes.Should().Be(10_000);
        drive.QuotaUsedBytes.Should().Be(900_000);
        drive.UsedPercent.Should().Be(90);
        drive.Warning.Should().BeTrue();
        dashboard.StorageByAgent.Should().ContainSingle().Which.Should().BeEquivalentTo(new AgentStorageDto(data.LinuxAgent, "vps-01", 10_000));

        dashboard.Volume.Should().HaveCount(14);
        dashboard.Volume[0].Day.Should().Be(new DateOnly(2026, 11, 28));
        dashboard.Volume[^1].Day.Should().Be(new DateOnly(2026, 12, 11));
        dashboard.Volume.Single(v => v.Day == new DateOnly(2026, 12, 11)).Should().BeEquivalentTo(new VolumeDayDto(new DateOnly(2026, 12, 11), 1000, 1));
        dashboard.Volume.Single(v => v.Day == new DateOnly(2026, 12, 10)).Should().BeEquivalentTo(new VolumeDayDto(new DateOnly(2026, 12, 10), 3500, 2));
        dashboard.Volume.Single(v => v.Day == new DateOnly(2026, 12, 1)).DataAddedBytes.Should().Be(7000);
        dashboard.Volume.Sum(v => v.DataAddedBytes).Should().Be(1000 + 3500 + 7000);

        // Two hourly jobs, a week ahead: 168 hours of two runs; Docs adds 2 000 bytes on average, Late 3 750.
        dashboard.Upcoming.Days.Should().Be(7);
        dashboard.Upcoming.Slots.Should().HaveCount(168);
        dashboard.Upcoming.Slots[0].Should().BeEquivalentTo(new UpcomingSlotDto(T0.AddHours(1), 2, 5750));
        dashboard.Upcoming.Slots.Should().OnlyContain(s => s.Runs == 2 && s.ExpectedBytes == 5750);
        dashboard.Upcoming.Next.Select(n => (n.JobName, n.At)).Take(2).Should().Equal(("Docs", T0.AddHours(1)), ("Late", T0.AddHours(1)));
        dashboard.Upcoming.Next.Should().HaveCount(8);
        dashboard.Upcoming.Next[0].AgentName.Should().Be("vps-01");
        dashboard.Upcoming.Next[0].ExpectedBytes.Should().Be(2000);
    }

    [Fact]
    public async Task TheDashboard_IsForSignedInUsersOnly_AndAnotherTenantsDataIsNotShown()
    {
        await using var data = await BuildAsync();
        var other = await TestTenants.CreateAsync(data.Factory, "Other");
        await using (var scope = TestTenants.Scope(data.Factory, other))
        {
            var empty = await scope.ServiceProvider.GetRequiredService<IDashboard>().GetAsync(T0, Ct);
            empty.Kpis.AgentsTotal.Should().Be(0);
            empty.Attention.Should().BeEmpty();
            empty.Volume.Should().OnlyContain(v => v.DataAddedBytes == 0);
            empty.Upcoming.Slots.Should().BeEmpty();
            empty.Health.SuccessRate7d.Should().BeNull();
        }

        using var viewerless = ApiClient.ForUrl(new Uri($"http://127.0.0.1:{data.Factory.HttpPort}"));
        (await viewerless.GetAsync("/api/v1/dashboard")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        var (viewer, _) = await SignedInAsync(data.Factory, Roles.Viewer);
        using (viewer)
        {
            using var response = await viewer.GetAsync("/api/v1/dashboard");
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            (await JsonOf(response)).GetProperty("kpis").GetProperty("agentsTotal").GetInt32().Should().Be(2);
        }
    }

    [Fact]
    public async Task TheAlertThresholds_ChangeTheWarning_AndTheLateDelay()
    {
        await using var data = await BuildAsync();

        // Default: 85 % and two periods. Raise the quota warning to 95 % and the late factor to 20 periods (20 hours for an hourly job).
        using var read = await data.Admin.GetAsync("/api/v1/settings/alerts");
        (await JsonOf(read)).GetProperty("quotaWarningPercent").GetInt32().Should().Be(85);
        using var saved = await data.Admin.SendAsync(HttpMethod.Put, "/api/v1/settings/alerts", new { quotaWarningPercent = 95, lateFactor = 20 });
        saved.StatusCode.Should().Be(HttpStatusCode.OK);

        var dashboard = await DashboardAsync(data);
        dashboard.Storage.WarningPercent.Should().Be(95);
        dashboard.Attention.Should().NotContain(a => a.Kind == "quotaWarning");
        // Late's last success is 30 hours old: still beyond 20 periods of one hour.
        dashboard.Attention.Should().Contain(a => a.Kind == "jobLate" && a.Name == "Late");

        using var invalid = await data.Admin.SendAsync(HttpMethod.Put, "/api/v1/settings/alerts", new { quotaWarningPercent = 10, lateFactor = 0 });
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // Back to the defaults.
        using var reset = await data.Admin.SendAsync(HttpMethod.Put, "/api/v1/settings/alerts", new { });
        (await JsonOf(reset)).GetProperty("quotaWarningPercent").GetInt32().Should().Be(85);
        (await AuditAsync(data.Factory, BackupHub.Domain.Audit.AuditAction.AlertThresholdsUpdated)).Should().HaveCount(2);
    }
}
