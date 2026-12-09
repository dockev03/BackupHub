using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BackupHub.Agent.Enrollment;
using BackupHub.Contracts;
using BackupHub.Contracts.V1;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Security;
using BackupHub.Infrastructure.Persistence;
using BackupHub.Server.IntegrationTests.Infrastructure;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BackupHub.Server.IntegrationTests;

/// <summary>
/// Phase 03, sub-step 03b: <c>GET /api/v1/agents/{id}/fs</c> against a stand-in agent speaking the protocol. The
/// request travels on the agent's stream with a correlation id; every status of the agent has its HTTP code; an
/// offline agent answers at once, a silent one within the timeout; an unreadable answer fails the request and keeps
/// the stream; each answer is audited, once per minute per directory.
/// </summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class FileBrowserEndpointTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Real Kestrel listeners, plain HTTP for the UI (the test client does not trust the generated certificate).</summary>
    private static async Task<ServerFactory> StartAsync(PostgresFixture postgres, string commandTimeout = "00:00:10")
    {
        var factory = await ServerFactory.CreateAsync(postgres, new Dictionary<string, string?>
        {
            ["BackupHub:Ui:AllowInsecureHttp"] = "true",
            ["BackupHub:Ui:HttpsPort"] = string.Empty,
            ["BackupHub:Agents:CommandTimeout"] = commandTimeout,
        });
        factory.StartKestrel();
        return factory;
    }

    private static async Task<ApiClient> SignedInAsync(ServerFactory factory, string role = Roles.Admin)
    {
        var user = await TestUsers.CreateAsync(factory, role);
        var client = Client(factory);
        await client.SignInAsync(user);
        return client;
    }

    private static ApiClient Client(ServerFactory factory) => ApiClient.ForUrl(new Uri($"http://127.0.0.1:{factory.HttpPort}"));

    private static string Url(Guid agentId, string? path = null, string? pageToken = null)
    {
        var query = new List<string>();
        if (path is not null)
        {
            query.Add($"path={Uri.EscapeDataString(path)}");
        }

        if (pageToken is not null)
        {
            query.Add($"pageToken={Uri.EscapeDataString(pageToken)}");
        }

        return $"/api/v1/agents/{agentId}/fs" + (query.Count == 0 ? string.Empty : "?" + string.Join('&', query));
    }

    private static async Task<JsonElement> JsonOf(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    private static async Task<string?> CodeOf(HttpResponseMessage response) =>
        (await JsonOf(response)).TryGetProperty("code", out var code) ? code.GetString() : null;

    private static async Task<List<AuditEntry>> AuditAsync(ServerFactory factory)
    {
        await using var scope = TestTenants.Scope(factory);
        var db = scope.ServiceProvider.GetRequiredService<BackupHubDbContext>();
        return await db.AuditEntries.AsNoTracking().Where(e => e.Action == AuditAction.AgentDirectoryBrowsed).ToListAsync(Ct);
    }

    private static CommandResponse Listing(string correlationId, string path, params FsEntry[] entries)
    {
        var response = new CommandResponse
        {
            CorrelationId = correlationId,
            Status = ResponseStatus.Ok,
            Directory = new Contracts.V1.DirectoryListing { Path = path },
        };
        response.Directory.Entries.AddRange(entries);
        return response;
    }

    [Fact]
    public async Task Browse_RequiresASignedInUser()
    {
        await using var factory = await StartAsync(postgres);
        using var anonymous = Client(factory);

        using var response = await anonymous.GetAsync(Url(Guid.NewGuid()));

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Browse_UnknownAgentOrAgentOfAnotherTenant_IsNotFound()
    {
        await using var factory = await StartAsync(postgres);
        var otherTenant = await TestTenants.CreateAsync(factory, "second");
        using var stranger = await EnrolledTestAgent.EnrollAsync(factory, otherTenant);
        await using var agent = await FakeAgent.ConnectAsync(factory, stranger);
        using var client = await SignedInAsync(factory);

        using (var response = await client.GetAsync(Url(Guid.NewGuid())))
        {
            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        using (var response = await client.GetAsync(Url(stranger.AgentId)))
        {
            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        await agent.ShouldHaveReceivedNothingAsync("nothing is sent to another tenant's agent");
    }

    [Fact]
    public async Task Browse_OfflineAgent_IsConflictAtOnce()
    {
        await using var factory = await StartAsync(postgres);
        using var enrolled = await EnrolledTestAgent.EnrollAsync(factory);
        using var client = await SignedInAsync(factory);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        using var response = await client.GetAsync(Url(enrolled.AgentId));

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await CodeOf(response)).Should().Be("agent_offline");
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5), "an offline agent is not waited for");
        (await AuditAsync(factory)).Should().BeEmpty("nothing was consulted");
    }

    [Theory]
    [InlineData(4097, "")]
    [InlineData(0, "bad\0token")]
    public async Task Browse_MalformedPathOrToken_IsBadRequest_WithoutReachingTheAgent(int pathLength, string pageToken)
    {
        await using var factory = await StartAsync(postgres);
        using var enrolled = await EnrolledTestAgent.EnrollAsync(factory);
        await using var agent = await FakeAgent.ConnectAsync(factory, enrolled);
        using var client = await SignedInAsync(factory);

        using var response = await client.GetAsync(Url(enrolled.AgentId, "/" + new string('a', Math.Max(0, pathLength - 1)), pageToken));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await agent.ShouldHaveReceivedNothingAsync("a malformed request is refused by the server");
    }

    [Fact]
    public async Task Browse_ForwardsPathAndToken_AndMapsTheListing_ForAViewerToo()
    {
        await using var factory = await StartAsync(postgres);
        using var enrolled = await EnrolledTestAgent.EnrollAsync(factory);
        await using var agent = await FakeAgent.ConnectAsync(factory, enrolled);
        using var viewer = await SignedInAsync(factory, Roles.Viewer);

        var request = viewer.GetAsync(Url(enrolled.AgentId, "/srv", "abc"));
        var sent = await agent.NextRequestAsync();
        sent.ListDirectory.Path.Should().Be("/srv");
        sent.ListDirectory.PageToken.Should().Be("abc");
        sent.ListDirectory.PageSize.Should().Be(0u, "the agent's default page size");
        var response = Listing(
            sent.CorrelationId,
            "/srv",
            new FsEntry { Name = "data", Type = FsEntryType.Directory, ModifiedUnixMs = 1_765_000_000_000, Readable = true },
            new FsEntry { Name = "notes.txt", Type = FsEntryType.File, SizeBytes = 42, Readable = false },
            new FsEntry { Name = "current", Type = FsEntryType.Symlink, Readable = true });
        response.Directory.NextPageToken = "next";
        await agent.AnswerAsync(response);

        using var result = await request;
        result.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = await JsonOf(result);
        json.GetProperty("path").GetString().Should().Be("/srv");
        json.GetProperty("nextPageToken").GetString().Should().Be("next");
        var entries = json.GetProperty("entries").EnumerateArray().ToList();
        entries.Select(e => e.GetProperty("type").GetString()).Should().Equal("directory", "file", "symlink");
        entries[0].GetProperty("modifiedAt").GetDateTimeOffset().Should().Be(DateTimeOffset.FromUnixTimeMilliseconds(1_765_000_000_000));
        entries[1].GetProperty("sizeBytes").GetInt64().Should().Be(42);
        entries[1].GetProperty("readable").GetBoolean().Should().BeFalse();
        entries[1].GetProperty("modifiedAt").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Theory]
    [InlineData(ResponseStatus.ErrorForbiddenPath, HttpStatusCode.Forbidden, "forbidden_path")]
    [InlineData(ResponseStatus.ErrorNotFound, HttpStatusCode.NotFound, "path_not_found")]
    [InlineData(ResponseStatus.ErrorInvalid, HttpStatusCode.BadRequest, "invalid_path")]
    [InlineData(ResponseStatus.ErrorBusy, HttpStatusCode.ServiceUnavailable, "agent_busy")]
    [InlineData(ResponseStatus.ErrorInternal, HttpStatusCode.BadGateway, "agent_error")]
    [InlineData(ResponseStatus.ErrorUnsupported, HttpStatusCode.BadGateway, "agent_error")]
    public async Task Browse_EachAgentStatus_HasItsHttpCode_AndIsAudited(ResponseStatus status, HttpStatusCode expected, string code)
    {
        await using var factory = await StartAsync(postgres);
        using var enrolled = await EnrolledTestAgent.EnrollAsync(factory);
        await using var agent = await FakeAgent.ConnectAsync(factory, enrolled);
        using var client = await SignedInAsync(factory);

        var request = client.GetAsync(Url(enrolled.AgentId, "/etc"));
        var sent = await agent.NextRequestAsync();
        await agent.AnswerAsync(new CommandResponse { CorrelationId = sent.CorrelationId, Status = status });

        using var response = await request;
        response.StatusCode.Should().Be(expected);
        (await CodeOf(response)).Should().Be(code);
        if (expected == HttpStatusCode.ServiceUnavailable)
        {
            response.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromSeconds(1));
        }

        var entry = (await AuditAsync(factory)).Should().ContainSingle().Subject;
        entry.Success.Should().BeFalse();
        entry.AgentId.Should().Be(enrolled.AgentId);
        entry.Target.Should().Be("/etc");
        entry.GetDetails()["status"].Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task Browse_SilentAgent_IsGatewayTimeout_AndTheStreamStaysOpen()
    {
        await using var factory = await StartAsync(postgres, commandTimeout: "00:00:01");
        using var enrolled = await EnrolledTestAgent.EnrollAsync(factory);
        await using var agent = await FakeAgent.ConnectAsync(factory, enrolled);
        using var client = await SignedInAsync(factory);

        using (var response = await client.GetAsync(Url(enrolled.AgentId)))
        {
            response.StatusCode.Should().Be(HttpStatusCode.GatewayTimeout);
            (await CodeOf(response)).Should().Be("agent_timeout");
        }

        // The late answer is dropped; the next request works on the same stream.
        var late = await agent.NextRequestAsync();
        await agent.AnswerAsync(Listing(late.CorrelationId, string.Empty));
        var request = client.GetAsync(Url(enrolled.AgentId));
        var sent = await agent.NextRequestAsync();
        await agent.AnswerAsync(Listing(sent.CorrelationId, string.Empty));
        using var ok = await request;
        ok.StatusCode.Should().Be(HttpStatusCode.OK);
        (await AuditAsync(factory)).Should().ContainSingle("the timed-out request reached no answer");
    }

    [Fact]
    public async Task Browse_UnreadableAnswer_IsBadGateway_AndTheStreamStaysOpen()
    {
        await using var factory = await StartAsync(postgres);
        using var enrolled = await EnrolledTestAgent.EnrollAsync(factory);
        await using var agent = await FakeAgent.ConnectAsync(factory, enrolled);
        using var client = await SignedInAsync(factory);

        var request = client.GetAsync(Url(enrolled.AgentId, "/srv"));
        var sent = await agent.NextRequestAsync();
        // Not the requested directory.
        await agent.AnswerAsync(Listing(sent.CorrelationId, "/etc"));
        using (var response = await request)
        {
            response.StatusCode.Should().Be(HttpStatusCode.BadGateway);
            (await CodeOf(response)).Should().Be("agent_error");
        }

        request = client.GetAsync(Url(enrolled.AgentId, "/srv"));
        sent = await agent.NextRequestAsync();
        // Unknown entry type.
        await agent.AnswerAsync(Listing(sent.CorrelationId, "/srv", new FsEntry { Name = "x", Type = FsEntryType.Unspecified }));
        using (var response = await request)
        {
            response.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        }

        // An answer nobody waits for changes nothing; the stream still serves requests.
        await agent.AnswerAsync(Listing(Guid.NewGuid().ToString("N"), "/srv"));
        request = client.GetAsync(Url(enrolled.AgentId, "/srv"));
        sent = await agent.NextRequestAsync();
        await agent.AnswerAsync(Listing(sent.CorrelationId, "/srv"));
        using (var response = await request)
        {
            response.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        (await AuditAsync(factory)).Should().ContainSingle("only the readable answer was a consultation");
    }

    [Fact]
    public async Task Browse_AgentDisconnectingWhileWaiting_IsConflict()
    {
        await using var factory = await StartAsync(postgres);
        using var enrolled = await EnrolledTestAgent.EnrollAsync(factory);
        var agent = await FakeAgent.ConnectAsync(factory, enrolled);
        using var client = await SignedInAsync(factory);

        var request = client.GetAsync(Url(enrolled.AgentId));
        await agent.NextRequestAsync();
        await agent.DisposeAsync();

        using var response = await request;
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await CodeOf(response)).Should().Be("agent_offline");
    }

    [Fact]
    public async Task Browse_AuditIsAggregatedPerMinuteAndDirectory()
    {
        await using var factory = await StartAsync(postgres);
        using var enrolled = await EnrolledTestAgent.EnrollAsync(factory);
        await using var agent = await FakeAgent.ConnectAsync(factory, enrolled);
        using var client = await SignedInAsync(factory);

        foreach (var (path, token) in new[] { ("/srv", ""), ("/srv", "page-2"), ("/srv", ""), ("/srv/data", "") })
        {
            var request = client.GetAsync(Url(enrolled.AgentId, path, token));
            var sent = await agent.NextRequestAsync();
            await agent.AnswerAsync(Listing(sent.CorrelationId, path));
            using var response = await request;
            response.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        var entries = await AuditAsync(factory);
        entries.Select(e => e.Target).Should().BeEquivalentTo(["/srv", "/srv/data"]);
        entries.Should().OnlyContain(e => e.Success && e.AgentId == enrolled.AgentId && e.UserId != null);
        entries.Single(e => e.Target == "/srv").GetDetails().Should().Contain("path", "/srv").And.Contain("status", "Ok");
    }

    /// <summary>A stand-in agent: opens <c>Connect</c>, then reads the server's requests and answers them by hand.</summary>
    private sealed class FakeAgent : IAsyncDisposable
    {
        private readonly AgentChannelClient _client;
        private readonly AsyncDuplexStreamingCall<AgentMessage, ServerMessage> _call;

        private FakeAgent(AgentChannelClient client, AsyncDuplexStreamingCall<AgentMessage, ServerMessage> call)
        {
            _client = client;
            _call = call;
        }

        public static async Task<FakeAgent> ConnectAsync(ServerFactory factory, EnrolledTestAgent agent)
        {
            var client = agent.Connect(factory);
            var call = client.Gateway.Connect(cancellationToken: Ct);
            await call.RequestStream.WriteAsync(new AgentMessage
            {
                Hello = new Hello { ProtocolVersion = AgentProtocol.Version, Info = AgentInfoFactory.Create(), AllowedRoots = { "/srv" } },
            }, Ct);
            (await call.ResponseStream.MoveNext(Ct)).Should().BeTrue();
            call.ResponseStream.Current.PayloadCase.Should().Be(ServerMessage.PayloadOneofCase.Welcome);
            return new FakeAgent(client, call);
        }

        public async Task<ServerMessage> NextRequestAsync()
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            (await _call.ResponseStream.MoveNext(timeout.Token)).Should().BeTrue();
            var message = _call.ResponseStream.Current;
            message.PayloadCase.Should().Be(ServerMessage.PayloadOneofCase.ListDirectory);
            message.CorrelationId.Should().NotBeEmpty();
            return message;
        }

        /// <summary>Waits briefly for a request that must not come. Ends the call: use it last.</summary>
        public async Task ShouldHaveReceivedNothingAsync(string because)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            wait.CancelAfter(TimeSpan.FromMilliseconds(500));
            var received = false;
            try
            {
                received = await _call.ResponseStream.MoveNext(wait.Token);
            }
            catch (RpcException e) when (e.StatusCode == StatusCode.Cancelled)
            {
            }
            catch (OperationCanceledException)
            {
            }

            received.Should().BeFalse(because);
        }

        public Task AnswerAsync(CommandResponse response) =>
            _call.RequestStream.WriteAsync(new AgentMessage { Response = response }, Ct);

        public async ValueTask DisposeAsync()
        {
            try
            {
                await _call.RequestStream.CompleteAsync();
            }
            catch (Exception e) when (e is RpcException or InvalidOperationException)
            {
                // Already ended.
            }

            _call.Dispose();
            _client.Dispose();
        }
    }
}
