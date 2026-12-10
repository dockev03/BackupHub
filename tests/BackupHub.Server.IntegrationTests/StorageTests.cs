using System.Net;
using System.Text.Json;
using BackupHub.Contracts.V1;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Security;
using BackupHub.Infrastructure.Jobs;
using BackupHub.Infrastructure.Persistence;
using BackupHub.Server.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static BackupHub.Server.IntegrationTests.Infrastructure.JobTestKit;

namespace BackupHub.Server.IntegrationTests;

/// <summary>
/// Phase 05, sub-step 05b (F13): the server measures each repository through its agent (<c>GetRepositoryStats</c>)
/// daily and after a prune, stores the figures and shows, per destination, the space used, the account's quota, a
/// 30-day trend and a warning beyond the threshold. The figures shown are exactly those the agent read from restic and
/// rclone (what the Google console shows is checked by hand).
/// </summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class StorageTests(PostgresFixture postgres)
{
    private const ulong GiB = 1024UL * 1024 * 1024;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record Setup(ServerFactory Factory, ApiClient Admin, EnrolledTestAgent Agent, Guid Destination, Guid JobId) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Admin.Dispose();
            Agent.Dispose();
            await Factory.DisposeAsync();
        }
    }

    private async Task<Setup> SetupAsync()
    {
        var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        var agent = await AgentAsync(factory);
        var destination = await DestinationAsync(admin, name: "Drive principal");
        var job = await JobAsync(admin, agent.AgentId, destination);
        return new Setup(factory, admin, agent, destination, job.GetProperty("job").GetProperty("id").GetGuid());
    }

    private static JobEvent Event(Guid runId, Guid jobId, JobEventType type) => new()
    {
        RunId = runId.ToString(),
        JobId = jobId.ToString(),
        Type = type,
        Trigger = RunTrigger.Manual,
        TimestampUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
    };

    /// <summary>A run that created the repository, and pruned it when <paramref name="pruned"/>.</summary>
    private static async Task RunAsync(FakeAgent agent, Guid jobId, bool pruned)
    {
        var runId = Guid.CreateVersion7();
        var succeeded = Event(runId, jobId, JobEventType.Succeeded);
        succeeded.Summary = new RunSummary { SnapshotId = "4f6c1b2a", RepositoryInitialized = true, Pruned = pruned };
        await agent.SendAsync(new AgentMessage { JobEvent = Event(runId, jobId, JobEventType.Started) });
        await agent.SendAsync(new AgentMessage { JobEvent = succeeded });
    }

    /// <summary>What the console of a 15 GiB Google account at 14 GiB would show.</summary>
    private static RepositoryStatsResult Figures() => new()
    {
        StoredBytes = 5 * GiB,
        UncompressedBytes = 8 * GiB,
        SnapshotCount = 12,
        QuotaTotalBytes = 15 * GiB,
        QuotaUsedBytes = 14 * GiB,
        QuotaFreeBytes = 1 * GiB,
        QuotaTrashedBytes = 100 * 1024 * 1024,
    };

    private static async Task AnswerStatsAsync(FakeAgent agent, Guid jobId, RepositoryStatsResult figures)
    {
        var request = await agent.NextRequestAsync(ServerMessage.PayloadOneofCase.GetRepositoryStats);
        request.GetRepositoryStats.JobId.Should().Be(jobId.ToString());
        await agent.AnswerAsync(new CommandResponse { CorrelationId = request.CorrelationId, Status = ResponseStatus.Ok, RepositoryStats = figures });
    }

    private static async Task<JsonElement> StorageAsync(ApiClient client)
    {
        using var response = await client.GetAsync("/api/v1/destinations/storage");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await JsonOf(response);
    }

    private static async Task<JsonElement> MeasuredDestinationAsync(ApiClient client)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            var destination = (await StorageAsync(client)).GetProperty("destinations")[0];
            if (destination.GetProperty("collectedAt").ValueKind != JsonValueKind.Null)
            {
                return destination;
            }

            DateTime.UtcNow.Should().BeBefore(deadline, "the measure should be stored within 10 s");
            await Task.Delay(50, Ct);
        }
    }

    private static async Task<int> MeasureCountAsync(ServerFactory factory)
    {
        await using var scope = TestTenants.Scope(factory);
        return await scope.ServiceProvider.GetRequiredService<BackupHubDbContext>().RepositoryStats.CountAsync(Ct);
    }

    [Fact]
    public async Task APrune_IsFollowedByAMeasure_AndTheSpaceAndQuotaShownAreTheAgentsFigures()
    {
        await using var setup = await SetupAsync();
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);

        await RunAsync(agent, setup.JobId, pruned: true);
        await AnswerStatsAsync(agent, setup.JobId, Figures());
        var destination = await MeasuredDestinationAsync(setup.Admin);

        destination.GetProperty("destinationId").GetGuid().Should().Be(setup.Destination);
        destination.GetProperty("name").GetString().Should().Be("Drive principal");
        destination.GetProperty("storedBytes").GetInt64().Should().Be((long)(5 * GiB));
        destination.GetProperty("quotaTotalBytes").GetInt64().Should().Be((long)(15 * GiB));
        destination.GetProperty("quotaUsedBytes").GetInt64().Should().Be((long)(14 * GiB));
        destination.GetProperty("quotaFreeBytes").GetInt64().Should().Be((long)GiB);
        destination.GetProperty("quotaTrashedBytes").GetInt64().Should().Be(100 * 1024 * 1024);
        destination.GetProperty("usedPercent").GetDouble().Should().BeApproximately(93.33, 0.01);
        destination.GetProperty("warning").GetBoolean().Should().BeTrue("93 % is beyond the default 85 %");
        var repository = destination.GetProperty("repositories").EnumerateArray().Single();
        repository.GetProperty("agentId").GetGuid().Should().Be(setup.Agent.AgentId);
        repository.GetProperty("snapshotCount").GetInt64().Should().Be(12);
        repository.GetProperty("uncompressedBytes").GetInt64().Should().Be((long)(8 * GiB));
        var trend = destination.GetProperty("trend").EnumerateArray().ToList();
        trend.Should().ContainSingle();
        trend[0].GetProperty("day").GetString().Should().Be(DateTime.UtcNow.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
        trend[0].GetProperty("storedBytes").GetInt64().Should().Be((long)(5 * GiB));
        var overview = await StorageAsync(setup.Admin);
        overview.GetProperty("warningPercent").GetInt32().Should().Be(85);
        overview.GetProperty("trendDays").GetInt32().Should().Be(30);
    }

    [Fact]
    public async Task ARunWithoutPrune_AsksForNoMeasure_AndAnAnswerWithoutQuota_LeavesTheQuotaUnknown()
    {
        await using var setup = await SetupAsync();
        await using (var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent))
        {
            await RunAsync(agent, setup.JobId, pruned: false);
            await agent.ShouldHaveReceivedNothingAsync("no prune, the daily pass will measure");
        }

        await using var again = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);
        var collector = setup.Factory.Services.GetRequiredService<RepositoryStatsCollector>();
        (await collector.QueueDueAsync(Ct)).Should().Be(1, "the repository exists, its agent is connected and it was never measured");
        var figures = Figures();
        figures.ClearQuotaTotalBytes();
        figures.ClearQuotaUsedBytes();
        figures.ClearQuotaFreeBytes();
        figures.ClearQuotaTrashedBytes();
        await AnswerStatsAsync(again, setup.JobId, figures);

        var destination = await MeasuredDestinationAsync(setup.Admin);
        destination.GetProperty("storedBytes").GetInt64().Should().Be((long)(5 * GiB));
        destination.GetProperty("quotaTotalBytes").ValueKind.Should().Be(JsonValueKind.Null);
        destination.GetProperty("usedPercent").ValueKind.Should().Be(JsonValueKind.Null);
        destination.GetProperty("warning").GetBoolean().Should().BeFalse();
        (await collector.QueueDueAsync(Ct)).Should().Be(0, "measured less than a day ago");
    }

    [Fact]
    public async Task ABusyAgent_IsAskedAgainLater_AndNothingIsStored()
    {
        await using var setup = await SetupAsync();
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);
        await RunAsync(agent, setup.JobId, pruned: true);

        var request = await agent.NextRequestAsync(ServerMessage.PayloadOneofCase.GetRepositoryStats);
        await agent.AnswerAsync(new CommandResponse { CorrelationId = request.CorrelationId, Status = ResponseStatus.ErrorBusy, Message = "A run is in progress." });

        await Task.Delay(300, Ct);
        (await MeasureCountAsync(setup.Factory)).Should().Be(0);
        (await setup.Factory.Services.GetRequiredService<RepositoryStatsCollector>().QueueDueAsync(Ct)).Should().Be(1);
    }

    [Fact]
    public async Task Refresh_IsForAdministrators_Audited_AndRefusedWhenThereIsNothingToMeasure()
    {
        await using var setup = await SetupAsync();
        using var repositories = await setup.Admin.GetAsync("/api/v1/repositories");
        var repositoryId = (await JsonOf(repositories))[0].GetProperty("id").GetGuid();
        string Url(Guid id) => $"/api/v1/repositories/{id}/stats/refresh";

        (await setup.Admin.PostAsync(Url(Guid.NewGuid()))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await CodeOf(await setup.Admin.PostAsync(Url(repositoryId)))).Should().Be("repository_not_initialized");

        await using (var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent))
        {
            await RunAsync(agent, setup.JobId, pruned: false);
            await agent.ShouldHaveReceivedNothingAsync("no prune");
        }

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (await CodeOf(await setup.Admin.PostAsync(Url(repositoryId))) != "agent_offline")
        {
            DateTime.UtcNow.Should().BeBefore(deadline, "the disconnection should be seen within 10 s");
            await Task.Delay(50, Ct);
        }

        var (viewerClient, _) = await SignedInAsync(setup.Factory, Roles.Viewer);
        using var viewer = viewerClient;
        (await viewer.PostAsync(Url(repositoryId))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await StorageAsync(viewer)).GetProperty("destinations").GetArrayLength().Should().Be(1, "reading is open to every user");

        await using var connected = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);
        using var accepted = await setup.Admin.PostAsync(Url(repositoryId));
        accepted.StatusCode.Should().Be(HttpStatusCode.Accepted);
        await AnswerStatsAsync(connected, setup.JobId, Figures());
        (await MeasuredDestinationAsync(setup.Admin)).GetProperty("storedBytes").GetInt64().Should().Be((long)(5 * GiB));

        var audit = await AuditAsync(setup.Factory, AuditAction.RepositoryStatsRequested);
        audit.Select(e => e.Success).Should().StartWith(false).And.EndWith(true).And.ContainSingle(success => success);
    }
}
