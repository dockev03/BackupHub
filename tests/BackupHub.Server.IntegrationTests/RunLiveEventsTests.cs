using System.Net;
using BackupHub.Contracts.V1;
using BackupHub.Server.IntegrationTests.Infrastructure;
using static BackupHub.Server.IntegrationTests.Infrastructure.JobTestKit;
using ProtoTrigger = BackupHub.Contracts.V1.RunTrigger;

namespace BackupHub.Server.IntegrationTests;

/// <summary>
/// Phase 04, sub-step 04e: a run's start, progress and end reach the browser on <c>GET /api/v1/events</c> (event
/// <c>run</c>), for the tenant of the session only, and progress only for a run the agent runs.
/// </summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class RunLiveEventsTests(PostgresFixture postgres)
{
    private static JobEvent Event(Guid runId, Guid jobId, JobEventType type) => new()
    {
        RunId = runId.ToString(),
        JobId = jobId.ToString(),
        Type = type,
        Trigger = ProtoTrigger.Manual,
        TimestampUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
    };

    private static JobEvent Progress(Guid runId, Guid jobId, double percent)
    {
        var progress = Event(runId, jobId, JobEventType.Progress);
        progress.Progress = new ProgressInfo { PercentDone = percent, FilesDone = 3, TotalFiles = 10, BytesDone = 1024, TotalBytes = 4096, SecondsElapsed = 5, SecondsRemaining = 7 };
        return progress;
    }

    [Fact]
    public async Task ARun_IsRelayedFromItsAcceptanceToItsEnd_WithoutNamesOrMessages()
    {
        await using var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        var agent = await AgentAsync(factory);
        var destination = await DestinationAsync(admin);
        var jobId = (await JobAsync(admin, agent.AgentId, destination)).GetProperty("job").GetProperty("id").GetGuid();
        await using var fake = await FakeAgent.ConnectAsync(factory, agent);
        await using var events = await SseTestClient.OpenAsync(admin);
        var runId = Guid.CreateVersion7();

        var call = admin.PostAsync($"/api/v1/jobs/{jobId}/run");
        var request = await fake.NextRequestAsync(ServerMessage.PayloadOneofCase.RunJobNow);
        await fake.AnswerAsync(new CommandResponse
        {
            CorrelationId = request.CorrelationId,
            Status = ResponseStatus.Ok,
            RunAccepted = new RunAccepted { RunId = runId.ToString() },
        });
        using (var response = await call)
        {
            response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        }

        var accepted = await events.NextAsync();
        accepted.Type.Should().Be("run");
        accepted.Json.GetProperty("kind").GetString().Should().Be("started");
        accepted.Json.GetProperty("status").GetString().Should().Be("Running");
        accepted.Json.GetProperty("runId").GetGuid().Should().Be(runId);
        accepted.Json.GetProperty("jobId").GetGuid().Should().Be(jobId);
        accepted.Data.Should().NotContain("tenant", "the tenant is never sent to the browser");

        // An unknown run and the progress of another job are not relayed; this one is.
        await fake.SendAsync(new AgentMessage { JobEvent = Progress(Guid.CreateVersion7(), jobId, 0.9) });
        await fake.SendAsync(new AgentMessage { JobEvent = Event(runId, jobId, JobEventType.Started) });
        await fake.SendAsync(new AgentMessage { JobEvent = Progress(runId, jobId, 0.4) });
        var progress = await events.NextAsync();
        progress.Json.GetProperty("kind").GetString().Should().Be("progress");
        progress.Json.GetProperty("runId").GetGuid().Should().Be(runId);
        progress.Json.GetProperty("progress").GetProperty("percentDone").GetDouble().Should().Be(0.4);
        progress.Json.GetProperty("progress").GetProperty("filesDone").GetInt64().Should().Be(3);
        progress.Json.GetProperty("progress").GetProperty("totalBytes").GetInt64().Should().Be(4096);

        var failed = Event(runId, jobId, JobEventType.Failed);
        failed.ErrorMessage = "secret-looking text that stays in the API";
        await fake.SendAsync(new AgentMessage { JobEvent = failed });
        var finished = await events.NextAsync();
        finished.Json.GetProperty("kind").GetString().Should().Be("finished");
        finished.Json.GetProperty("status").GetString().Should().Be("Failed");
        finished.Data.Should().NotContain("secret-looking");

        // A replayed end changes nothing, and a late progress of an ended run is dropped.
        await fake.SendAsync(new AgentMessage { JobEvent = failed });
        await fake.SendAsync(new AgentMessage { JobEvent = Progress(runId, jobId, 0.99) });
        (await events.CollectAsync(TimeSpan.FromMilliseconds(600))).Should().BeEmpty();
    }
}
