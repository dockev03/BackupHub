using System.Net;
using BackupHub.Contracts.V1;
using BackupHub.Server.IntegrationTests.Infrastructure;
using static BackupHub.Server.IntegrationTests.Infrastructure.JobTestKit;

namespace BackupHub.Server.IntegrationTests;

/// <summary>
/// Phase 04, sub-step 04d-2 (F12): the upload limit of a job, with optional windows (hours and days), validated by the
/// server, stored with the job and carried by <c>RunJobNow</c> for the agent to work out when a run starts.
/// </summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class BandwidthTests(PostgresFixture postgres)
{
    private static readonly object[] Docs = Paths("/srv/docs");
    private static readonly string[] WeekdaysOnly = ["weekdays"];
    private static readonly string[] SatSun = ["sat", "sun"];
    private static readonly string[] Mon = ["mon"];
    private static readonly string[] Funday = ["funday"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static object Limit() => new
    {
        defaultKiBPerSecond = 512,
        timeZone = "Europe/Paris",
        windows = new object[]
        {
            new { start = "08:00", end = "19:00", days = WeekdaysOnly, kiBPerSecond = 2048 },
            new { start = "22:00", end = "06:00", days = SatSun, kiBPerSecond = (int?)null },
        },
    };

    private sealed record Setup(ServerFactory Factory, ApiClient Admin, EnrolledTestAgent Agent, Guid Destination) : IAsyncDisposable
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
        return new Setup(factory, admin, agent, await DestinationAsync(admin));
    }

    private static Task<HttpResponseMessage> CreateAsync(Setup setup, object? bandwidth, string name = "Documents") =>
        setup.Admin.PostAsync("/api/v1/jobs", new { agentId = setup.Agent.AgentId, destinationId = setup.Destination, name, sources = Docs, bandwidth });

    [Fact]
    public async Task AJob_WithoutLimit_HasNone()
    {
        await using var setup = await SetupAsync();

        using var response = await CreateAsync(setup, null);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        (await JsonOf(response)).GetProperty("job").GetProperty("bandwidth").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
    }

    [Fact]
    public async Task Create_StoresTheLimit_NormalizesTheDays_AndReturnsItOnEveryRead()
    {
        await using var setup = await SetupAsync();

        using var created = await CreateAsync(setup, Limit());

        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var job = (await JsonOf(created)).GetProperty("job");
        var id = job.GetProperty("id").GetGuid();
        using var read = await setup.Admin.GetAsync($"/api/v1/jobs/{id}");
        using var list = await setup.Admin.GetAsync("/api/v1/jobs");
        foreach (var bandwidth in new[] { job.GetProperty("bandwidth"), (await JsonOf(read)).GetProperty("bandwidth"), (await JsonOf(list))[0].GetProperty("bandwidth") })
        {
            bandwidth.GetProperty("defaultKiBPerSecond").GetInt32().Should().Be(512);
            bandwidth.GetProperty("timeZone").GetString().Should().Be("Europe/Paris");
            var windows = bandwidth.GetProperty("windows");
            windows.GetArrayLength().Should().Be(2);
            windows[0].GetProperty("start").GetString().Should().Be("08:00");
            windows[0].GetProperty("end").GetString().Should().Be("19:00");
            windows[0].GetProperty("days").EnumerateArray().Select(d => d.GetString()).Should().Equal("mon", "tue", "wed", "thu", "fri");
            windows[0].GetProperty("kiBPerSecond").GetInt32().Should().Be(2048);
            windows[1].GetProperty("days").EnumerateArray().Select(d => d.GetString()).Should().Equal("sat", "sun");
            windows[1].GetProperty("kiBPerSecond").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
        }
    }

    [Fact]
    public async Task TheTimeZone_DefaultsToParis()
    {
        await using var setup = await SetupAsync();

        using var created = await CreateAsync(setup, new { defaultKiBPerSecond = 100 });

        created.StatusCode.Should().Be(HttpStatusCode.Created);
        (await JsonOf(created)).GetProperty("job").GetProperty("bandwidth").GetProperty("timeZone").GetString().Should().Be("Europe/Paris");
    }

    [Fact]
    public async Task Update_ReplacesTheLimit_AndAnUpdateWithoutOneRemovesIt()
    {
        await using var setup = await SetupAsync();
        using var created = await CreateAsync(setup, Limit());
        var job = (await JsonOf(created)).GetProperty("job");
        var path = $"/api/v1/jobs/{job.GetProperty("id").GetGuid()}";

        using var changed = await setup.Admin.SendAsync(HttpMethod.Put, path, new
        {
            name = "Documents",
            enabled = true,
            sources = Docs,
            bandwidth = new { defaultKiBPerSecond = 64, timeZone = "Asia/Tokyo" },
        });

        changed.StatusCode.Should().Be(HttpStatusCode.OK);
        var after = await JsonOf(changed);
        after.GetProperty("revision").GetInt32().Should().Be(2);
        after.GetProperty("bandwidth").GetProperty("defaultKiBPerSecond").GetInt32().Should().Be(64);
        after.GetProperty("bandwidth").GetProperty("timeZone").GetString().Should().Be("Asia/Tokyo");
        after.GetProperty("bandwidth").GetProperty("windows").GetArrayLength().Should().Be(0);

        using var removed = await setup.Admin.SendAsync(HttpMethod.Put, path, new { name = "Documents", enabled = true, sources = Docs });

        removed.StatusCode.Should().Be(HttpStatusCode.OK);
        var last = await JsonOf(removed);
        last.GetProperty("revision").GetInt32().Should().Be(3);
        last.GetProperty("bandwidth").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
    }

    public static TheoryData<string, object, string> InvalidLimits() => new()
    {
        { "default too small", new { defaultKiBPerSecond = 0 }, "bandwidth" },
        { "default too large", new { defaultKiBPerSecond = 2_000_000_000 }, "bandwidth" },
        { "unknown zone", new { timeZone = "Mars/Olympus", defaultKiBPerSecond = 10 }, "bandwidth" },
        { "bad start", new { windows = new[] { new { start = "8h", end = "19:00", days = Mon, kiBPerSecond = 10 } } }, "bandwidth.windows[0]" },
        { "same start and end", new { windows = new[] { new { start = "08:00", end = "08:00", days = Mon, kiBPerSecond = 10 } } }, "bandwidth.windows[0]" },
        { "unknown day", new { windows = new[] { new { start = "08:00", end = "09:00", days = Funday, kiBPerSecond = 10 } } }, "bandwidth.windows[0]" },
        { "window limit zero", new { windows = new[] { new { start = "08:00", end = "09:00", days = Mon, kiBPerSecond = 0 } } }, "bandwidth.windows[0]" },
        {
            "overlap",
            new
            {
                windows = new[]
                {
                    new { start = "08:00", end = "12:00", days = WeekdaysOnly, kiBPerSecond = 10 },
                    new { start = "11:00", end = "14:00", days = Mon, kiBPerSecond = 20 },
                },
            },
            "bandwidth"
        },
    };

    [Theory]
    [MemberData(nameof(InvalidLimits))]
    public async Task AnInvalidLimit_IsRefused_WithTheFieldNamed(string reason, object bandwidth, string field)
    {
        await using var setup = await SetupAsync();

        using var response = await CreateAsync(setup, bandwidth);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, reason);
        (await JsonOf(response)).GetProperty("errors").TryGetProperty(field, out _).Should().BeTrue(reason);
        using var list = await setup.Admin.GetAsync("/api/v1/jobs");
        (await JsonOf(list)).GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task TooManyWindows_AreRefused()
    {
        await using var setup = await SetupAsync();
        var windows = Enumerable.Range(0, 17).Select(i => new { start = $"{i % 24:00}:00", end = $"{i % 24:00}:30", days = Mon, kiBPerSecond = 10 }).ToArray();

        using var response = await CreateAsync(setup, new { windows });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await JsonOf(response)).GetProperty("errors").TryGetProperty("bandwidth", out _).Should().BeTrue();
    }

    [Fact]
    public async Task AllTheErrors_AreReportedTogether()
    {
        await using var setup = await SetupAsync();

        using var response = await setup.Admin.PostAsync("/api/v1/jobs", new
        {
            agentId = setup.Agent.AgentId,
            destinationId = setup.Destination,
            name = "",
            sources = Docs,
            bandwidth = new { defaultKiBPerSecond = 0 },
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var errors = (await JsonOf(response)).GetProperty("errors");
        errors.TryGetProperty("name", out _).Should().BeTrue();
        errors.TryGetProperty("bandwidth", out _).Should().BeTrue();
    }

    [Fact]
    public async Task RunJobNow_CarriesTheLimit_ForTheAgentToWorkOut()
    {
        await using var setup = await SetupAsync();
        using var created = await CreateAsync(setup, Limit());
        var jobId = (await JsonOf(created)).GetProperty("job").GetProperty("id").GetGuid();
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);

        var call = setup.Admin.PostAsync($"/api/v1/jobs/{jobId}/run");
        var request = await agent.NextRequestAsync(ServerMessage.PayloadOneofCase.RunJobNow);
        await agent.AnswerAsync(new CommandResponse
        {
            CorrelationId = request.CorrelationId,
            Status = ResponseStatus.Ok,
            RunAccepted = new RunAccepted { RunId = Guid.CreateVersion7().ToString() },
        });
        using var response = await call;

        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var bandwidth = request.RunJobNow.Job.Bandwidth;
        bandwidth.DefaultKibPerSecond.Should().Be(512);
        bandwidth.TimeZone.Should().Be("Europe/Paris");
        bandwidth.Windows.Should().HaveCount(2);
        bandwidth.Windows[0].StartMinute.Should().Be(8 * 60);
        bandwidth.Windows[0].EndMinute.Should().Be(19 * 60);
        bandwidth.Windows[0].Days.Should().Be(31);
        bandwidth.Windows[0].KibPerSecond.Should().Be(2048);
        bandwidth.Windows[1].StartMinute.Should().Be(22 * 60);
        bandwidth.Windows[1].EndMinute.Should().Be(6 * 60);
        bandwidth.Windows[1].Days.Should().Be(96);
        bandwidth.Windows[1].KibPerSecond.Should().Be(0);
    }

    [Fact]
    public async Task RunJobNow_ForAJobWithoutLimit_CarriesNone()
    {
        await using var setup = await SetupAsync();
        using var created = await CreateAsync(setup, null);
        var jobId = (await JsonOf(created)).GetProperty("job").GetProperty("id").GetGuid();
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);

        var call = setup.Admin.PostAsync($"/api/v1/jobs/{jobId}/run");
        var request = await agent.NextRequestAsync(ServerMessage.PayloadOneofCase.RunJobNow);
        await agent.AnswerAsync(new CommandResponse
        {
            CorrelationId = request.CorrelationId,
            Status = ResponseStatus.Ok,
            RunAccepted = new RunAccepted { RunId = Guid.CreateVersion7().ToString() },
        });
        using var _ = await call;

        request.RunJobNow.Job.Bandwidth.Should().BeNull();
    }

    [Fact]
    public async Task AViewer_CannotSetTheLimit()
    {
        await using var setup = await SetupAsync();
        using var created = await CreateAsync(setup, null);
        var path = $"/api/v1/jobs/{(await JsonOf(created)).GetProperty("job").GetProperty("id").GetGuid()}";
        var (viewer, _) = await SignedInAsync(setup.Factory, BackupHub.Domain.Security.Roles.Viewer);
        using var _viewer = viewer;

        using var response = await viewer.SendAsync(HttpMethod.Put, path, new { name = "Documents", enabled = true, sources = Docs, bandwidth = Limit() });

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
