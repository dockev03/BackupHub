using System.Net;
using System.Text.Json;
using BackupHub.Contracts.V1;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Security;
using BackupHub.Infrastructure.Persistence;
using BackupHub.Server.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static BackupHub.Server.IntegrationTests.Infrastructure.JobTestKit;

namespace BackupHub.Server.IntegrationTests;

/// <summary>
/// Phase 07, sub-step 07a-1 (F21, F24): <c>/api/v1/jobs/{id}/snapshots</c> asks the job's agent for its snapshots, a
/// level of a snapshot's tree and the comparison of two snapshots. Readers may use them; another tenant's job is not
/// found; browsing is audited per minute and a comparison each time; an answer out of form is a 502.
/// </summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class SnapshotTests(PostgresFixture postgres)
{
    private static readonly string IdA = new('a', 64);
    private static readonly string IdB = new('b', 64);
    private static readonly Guid InstanceId = Guid.Parse("0193c6a4-0000-7000-8000-0000000000db");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record Setup(ServerFactory Factory, ApiClient Admin, ApiClient Viewer, EnrolledTestAgent Agent, FakeAgent Fake, Guid JobId) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Admin.Dispose();
            Viewer.Dispose();
            await Fake.DisposeAsync();
            Agent.Dispose();
            await Factory.DisposeAsync();
        }
    }

    private async Task<Setup> SetupAsync()
    {
        var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        var (viewer, _) = await SignedInAsync(factory, Roles.Viewer);
        var agent = await AgentAsync(factory);
        var destination = await DestinationAsync(admin);
        var job = await JobAsync(admin, agent.AgentId, destination);
        var fake = await FakeAgent.ConnectAsync(factory, agent, FakeAgent.NoJobsScheduleRevision);
        return new Setup(factory, admin, viewer, agent, fake, job.GetProperty("job").GetProperty("id").GetGuid());
    }

    /// <summary>Sends the request, answers the command it caused with <paramref name="answer"/>, returns the HTTP response.</summary>
    private static async Task<HttpResponseMessage> AskAsync(
        ApiClient client,
        FakeAgent agent,
        string url,
        ServerMessage.PayloadOneofCase expected,
        Func<ServerMessage, CommandResponse> answer)
    {
        var request = client.GetAsync(url);
        var sent = await agent.NextRequestAsync(expected);
        var response = answer(sent);
        response.CorrelationId = sent.CorrelationId;
        await agent.AnswerAsync(response);
        return await request;
    }

    private static async Task<string?> CodeOf(HttpResponseMessage response) =>
        (await JsonOf(response)).TryGetProperty("code", out var code) ? code.GetString() : null;

    private static async Task<List<AuditEntry>> AuditAsync(ServerFactory factory, AuditAction action)
    {
        await using var scope = TestTenants.Scope(factory);
        var db = scope.ServiceProvider.GetRequiredService<BackupHubDbContext>();
        return await db.AuditEntries.AsNoTracking().Where(e => e.Action == action).ToListAsync(Ct);
    }

    private static SnapshotInfo Snapshot(string id, string parent = "") => new()
    {
        Id = id,
        TimeUnixMs = 1_765_440_000_000,
        Hostname = "vps-01",
        Paths = { "/srv/data" },
        Tags = { "bh-job:x" },
        Parent = parent,
        TotalBytesProcessed = 4096,
    };

    [Fact]
    public async Task TheSnapshots_AreListed_ForAReader_WithTheFilterBuiltFromTheQuery()
    {
        await using var setup = await SetupAsync();

        using var response = await AskAsync(
            setup.Viewer,
            setup.Fake,
            $"/api/v1/jobs/{setup.JobId}/snapshots?kind=database&instanceId={InstanceId}&database=shop",
            ServerMessage.PayloadOneofCase.ListSnapshots,
            sent =>
            {
                sent.ListSnapshots.JobId.Should().Be(setup.JobId.ToString());
                sent.ListSnapshots.Kind.Should().Be(SnapshotKind.Database);
                sent.ListSnapshots.InstanceId.Should().Be(InstanceId.ToString());
                sent.ListSnapshots.Database.Should().Be("shop");
                return new CommandResponse { Status = ResponseStatus.Ok, Snapshots = new SnapshotList { Snapshots = { Snapshot(IdB, IdA), Snapshot(IdA) }, Truncated = true } };
            });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = await JsonOf(response);
        json.GetProperty("truncated").GetBoolean().Should().BeTrue();
        var snapshots = json.GetProperty("snapshots").EnumerateArray().ToList();
        snapshots.Select(s => s.GetProperty("id").GetString()).Should().Equal(IdB, IdA);
        snapshots[0].GetProperty("shortId").GetString().Should().Be("bbbbbbbb");
        snapshots[0].GetProperty("parent").GetString().Should().Be(IdA);
        snapshots[1].GetProperty("parent").ValueKind.Should().Be(JsonValueKind.Null);
        snapshots[0].GetProperty("time").GetDateTimeOffset().Should().Be(DateTimeOffset.FromUnixTimeMilliseconds(1_765_440_000_000));
        snapshots[0].GetProperty("paths").EnumerateArray().Select(p => p.GetString()).Should().Equal("/srv/data");
        snapshots[0].GetProperty("totalBytesProcessed").GetInt64().Should().Be(4096);
        snapshots[0].GetProperty("dataAddedBytes").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task ARepositoryNotCreatedYet_HasNoSnapshot()
    {
        await using var setup = await SetupAsync();

        using var response = await AskAsync(
            setup.Admin,
            setup.Fake,
            $"/api/v1/jobs/{setup.JobId}/snapshots",
            ServerMessage.PayloadOneofCase.ListSnapshots,
            sent =>
            {
                sent.ListSnapshots.Kind.Should().Be(SnapshotKind.Unspecified);
                return new CommandResponse { Status = ResponseStatus.ErrorNotFound, Message = "The repository does not exist yet: no run created it." };
            });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await JsonOf(response)).GetProperty("snapshots").GetArrayLength().Should().Be(0);
    }

    [Theory]
    [InlineData("kind=other")]
    [InlineData("kind=database")]
    [InlineData("kind=paths&instanceId=0193c6a4-0000-7000-8000-0000000000db")]
    [InlineData("kind=compose&database=shop")]
    [InlineData("kind=paths&project=web")]
    public async Task AFilterOutOfForm_IsRefused_WithoutAskingTheAgent(string query)
    {
        await using var setup = await SetupAsync();

        using var response = await setup.Admin.GetAsync($"/api/v1/jobs/{setup.JobId}/snapshots?{query}");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await setup.Fake.ShouldHaveReceivedNothingAsync("the form is checked first");
    }

    [Fact]
    public async Task ADirectoryOfASnapshot_IsListed_AndItsBrowsingAuditedOncePerMinute()
    {
        await using var setup = await SetupAsync();
        var url = $"/api/v1/jobs/{setup.JobId}/snapshots/{IdA}/tree?path=/srv/data";

        for (var i = 0; i < 2; i++)
        {
            using var response = await AskAsync(setup.Viewer, setup.Fake, url, ServerMessage.PayloadOneofCase.ListSnapshotDirectory, sent =>
            {
                sent.ListSnapshotDirectory.SnapshotId.Should().Be(IdA);
                sent.ListSnapshotDirectory.Path.Should().Be("/srv/data");
                sent.ListSnapshotDirectory.PageToken.Should().BeEmpty();
                var listing = new DirectoryListing { Path = "/srv/data", NextPageToken = "MTBhLnR4dA" };
                listing.Entries.Add(new FsEntry { Name = "sub", Type = FsEntryType.Directory, Readable = true });
                listing.Entries.Add(new FsEntry { Name = "a.txt", Type = FsEntryType.File, SizeBytes = 5, ModifiedUnixMs = 1_765_440_000_000, Readable = true });
                return new CommandResponse { Status = ResponseStatus.Ok, SnapshotDirectory = listing };
            });

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var json = await JsonOf(response);
            json.GetProperty("path").GetString().Should().Be("/srv/data");
            json.GetProperty("nextPageToken").GetString().Should().Be("MTBhLnR4dA");
            var entries = json.GetProperty("entries").EnumerateArray().ToList();
            entries.Select(e => e.GetProperty("type").GetString()).Should().Equal("directory", "file");
            entries[1].GetProperty("sizeBytes").GetInt64().Should().Be(5);
        }

        var entry = (await AuditAsync(setup.Factory, AuditAction.SnapshotBrowsed)).Should().ContainSingle().Subject;
        entry.Success.Should().BeTrue();
        entry.AgentId.Should().Be(setup.Agent.AgentId);
        entry.Target.Should().Be("/srv/data");
        entry.GetDetails()["snapshotId"].Should().Be(IdA);
        entry.GetDetails()["jobId"].Should().Be(setup.JobId.ToString());
    }

    [Fact]
    public async Task TheRootOfASnapshot_IsAskedWhenNoPathIsGiven()
    {
        await using var setup = await SetupAsync();

        using var response = await AskAsync(setup.Admin, setup.Fake, $"/api/v1/jobs/{setup.JobId}/snapshots/{IdA[..8]}/tree", ServerMessage.PayloadOneofCase.ListSnapshotDirectory, sent =>
        {
            sent.ListSnapshotDirectory.Path.Should().Be("/");
            return new CommandResponse { Status = ResponseStatus.Ok, SnapshotDirectory = new DirectoryListing { Path = "/" } };
        });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData(ResponseStatus.ErrorNotFound, HttpStatusCode.NotFound, "snapshot_not_found")]
    [InlineData(ResponseStatus.ErrorInvalid, HttpStatusCode.BadRequest, "invalid_request")]
    [InlineData(ResponseStatus.ErrorBusy, HttpStatusCode.ServiceUnavailable, "agent_busy")]
    [InlineData(ResponseStatus.ErrorInternal, HttpStatusCode.BadGateway, "agent_error")]
    public async Task ARefusalOfTheAgent_IsMapped_AndAudited(ResponseStatus status, HttpStatusCode expected, string code)
    {
        await using var setup = await SetupAsync();

        using var response = await AskAsync(setup.Admin, setup.Fake, $"/api/v1/jobs/{setup.JobId}/snapshots/{IdA}/tree?path=/srv", ServerMessage.PayloadOneofCase.ListSnapshotDirectory,
            _ => new CommandResponse { Status = status, Message = "restic: wrong answer from the destination" });

        response.StatusCode.Should().Be(expected);
        (await CodeOf(response)).Should().Be(code);
        (await AuditAsync(setup.Factory, AuditAction.SnapshotBrowsed)).Should().ContainSingle().Which.Success.Should().BeFalse();
    }

    [Fact]
    public async Task AListingOfAnotherPath_IsABadGateway()
    {
        await using var setup = await SetupAsync();

        using var response = await AskAsync(setup.Admin, setup.Fake, $"/api/v1/jobs/{setup.JobId}/snapshots/{IdA}/tree?path=/srv", ServerMessage.PayloadOneofCase.ListSnapshotDirectory,
            _ => new CommandResponse { Status = ResponseStatus.Ok, SnapshotDirectory = new DirectoryListing { Path = "/etc" } });

        response.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        (await CodeOf(response)).Should().Be("agent_error");
    }

    [Fact]
    public async Task AFileBrowserListing_DoesNotAnswerASnapshotRequest()
    {
        await using var setup = await SetupAsync();

        using var response = await AskAsync(setup.Admin, setup.Fake, $"/api/v1/jobs/{setup.JobId}/snapshots/{IdA}/tree?path=/srv", ServerMessage.PayloadOneofCase.ListSnapshotDirectory,
            _ => new CommandResponse { Status = ResponseStatus.Ok, Directory = new DirectoryListing { Path = "/srv" } });

        response.StatusCode.Should().Be(HttpStatusCode.BadGateway);
    }

    [Theory]
    [InlineData("LATEST", "/srv")]
    [InlineData("aaaa", "/srv")]
    [InlineData("aaaaaaaa", "srv")]
    public async Task ATreeRequestOutOfForm_IsRefused(string snapshot, string path)
    {
        await using var setup = await SetupAsync();

        using var response = await setup.Admin.GetAsync($"/api/v1/jobs/{setup.JobId}/snapshots/{snapshot}/tree?path={Uri.EscapeDataString(path)}");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await setup.Fake.ShouldHaveReceivedNothingAsync("the form is checked first");
    }

    [Fact]
    public async Task TwoSnapshots_AreCompared_AndTheComparisonAudited()
    {
        await using var setup = await SetupAsync();

        using var response = await AskAsync(setup.Viewer, setup.Fake, $"/api/v1/jobs/{setup.JobId}/snapshots/diff?from={IdA}&to={IdB[..8]}", ServerMessage.PayloadOneofCase.DiffSnapshots, sent =>
        {
            sent.DiffSnapshots.FromSnapshotId.Should().Be(IdA);
            sent.DiffSnapshots.ToSnapshotId.Should().Be("bbbbbbbb");
            return new CommandResponse
            {
                Status = ResponseStatus.Ok,
                SnapshotDiff = new SnapshotDiff
                {
                    Changes =
                    {
                        new SnapshotChange { Path = "/srv/a.txt", Kind = SnapshotChangeKind.Modified },
                        new SnapshotChange { Path = "/srv/new/", Kind = SnapshotChangeKind.Added },
                        new SnapshotChange { Path = "/srv/old.txt", Kind = SnapshotChangeKind.Removed },
                        new SnapshotChange { Path = "/srv/l", Kind = SnapshotChangeKind.TypeChanged },
                    },
                    ChangedFiles = 1,
                    AddedFiles = 1,
                    AddedDirs = 1,
                    AddedBytes = 2043,
                    RemovedFiles = 1,
                    RemovedBytes = 1697,
                },
            };
        });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = await JsonOf(response);
        json.GetProperty("from").GetString().Should().Be(IdA);
        json.GetProperty("truncated").GetBoolean().Should().BeFalse();
        json.GetProperty("changes").EnumerateArray().Select(c => (c.GetProperty("path").GetString(), c.GetProperty("kind").GetString()))
            .Should().Equal(("/srv/a.txt", "modified"), ("/srv/new/", "added"), ("/srv/old.txt", "removed"), ("/srv/l", "typeChanged"));
        var statistics = json.GetProperty("statistics");
        statistics.GetProperty("addedBytes").GetInt64().Should().Be(2043);
        statistics.GetProperty("removedFiles").GetInt64().Should().Be(1);
        statistics.GetProperty("changedFiles").GetInt64().Should().Be(1);

        var entry = (await AuditAsync(setup.Factory, AuditAction.SnapshotsCompared)).Should().ContainSingle().Subject;
        entry.Success.Should().BeTrue();
        entry.GetDetails()["from"].Should().Be(IdA);
        entry.GetDetails()["to"].Should().Be("bbbbbbbb");
    }

    [Fact]
    public async Task AComparisonWithAnUnknownChangeKind_IsABadGateway()
    {
        await using var setup = await SetupAsync();

        using var response = await AskAsync(setup.Admin, setup.Fake, $"/api/v1/jobs/{setup.JobId}/snapshots/diff?from={IdA}&to={IdB}", ServerMessage.PayloadOneofCase.DiffSnapshots,
            _ => new CommandResponse { Status = ResponseStatus.Ok, SnapshotDiff = new SnapshotDiff { Changes = { new SnapshotChange { Path = "/a" } } } });

        response.StatusCode.Should().Be(HttpStatusCode.BadGateway);
    }

    [Theory]
    [InlineData("from=aaaaaaaa")]
    [InlineData("from=aaaaaaaa&to=--help")]
    public async Task AComparisonOutOfForm_IsRefused(string query)
    {
        await using var setup = await SetupAsync();

        using var response = await setup.Admin.GetAsync($"/api/v1/jobs/{setup.JobId}/snapshots/diff?{query}");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await setup.Fake.ShouldHaveReceivedNothingAsync("the form is checked first");
    }

    [Fact]
    public async Task AnUnknownJob_IsNotFound_AndAnOfflineAgentAConflict()
    {
        await using var setup = await SetupAsync();

        (await setup.Admin.GetAsync($"/api/v1/jobs/{Guid.NewGuid()}/snapshots")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        await setup.Fake.DisposeAsync();

        using var offline = await setup.Admin.GetAsync($"/api/v1/jobs/{setup.JobId}/snapshots");
        offline.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await CodeOf(offline)).Should().Be("agent_offline");
    }

    [Fact]
    public async Task AnotherTenantsJob_IsNotFound()
    {
        await using var setup = await SetupAsync();
        var otherTenant = await TestTenants.CreateAsync(setup.Factory, "Other");
        var (stranger, _) = await SignedInAsync(setup.Factory, Roles.Admin, otherTenant);
        using (stranger)
        {
            (await stranger.GetAsync($"/api/v1/jobs/{setup.JobId}/snapshots")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await stranger.GetAsync($"/api/v1/jobs/{setup.JobId}/snapshots/{IdA}/tree")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await stranger.GetAsync($"/api/v1/jobs/{setup.JobId}/snapshots/diff?from={IdA}&to={IdB}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        await setup.Fake.ShouldHaveReceivedNothingAsync("another tenant never reaches the agent");
    }

    [Fact]
    public async Task Anonymous_IsUnauthorized()
    {
        await using var setup = await SetupAsync();
        using var anonymous = ApiClient.ForUrl(new Uri($"http://127.0.0.1:{setup.Factory.HttpPort}"));

        (await anonymous.GetAsync($"/api/v1/jobs/{setup.JobId}/snapshots")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }
}
