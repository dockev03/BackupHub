using System.Net;
using BackupHub.Application.Agents;
using BackupHub.Contracts;
using BackupHub.Contracts.V1;
using BackupHub.Domain.Agents;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Security;
using BackupHub.Infrastructure.Persistence;
using BackupHub.Server.Agents;
using BackupHub.Server.IntegrationTests.Infrastructure;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BackupHub.Server.IntegrationTests;

/// <summary>
/// Phase 02, sub-step 02b-2b: revocation (stream closed at once, reconnection refused), a silent agent goes offline,
/// and the presence events reach the browser over Server-Sent Events, filtered on the session's tenant (S19).
/// </summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class AgentPresenceTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Hello NewHello() => new()
    {
        ProtocolVersion = AgentProtocol.Version,
        Info = new AgentInfo { Hostname = "vps-01", Os = "linux", OsVersion = "Debian 13", Arch = "x64", AgentVersion = "0.2.1" },
    };

    /// <summary>Real Kestrel listeners, plain HTTP for the UI (the test client does not trust the generated certificate).</summary>
    private static async Task<ServerFactory> StartAsync(PostgresFixture postgres, Dictionary<string, string?>? settings = null)
    {
        var merged = new Dictionary<string, string?>
        {
            ["BackupHub:Ui:AllowInsecureHttp"] = "true",
            ["BackupHub:Ui:HttpsPort"] = string.Empty,
        };
        foreach (var (key, value) in settings ?? [])
        {
            merged[key] = value;
        }

        var factory = await ServerFactory.CreateAsync(postgres, merged);
        factory.StartKestrel();
        return factory;
    }

    private static async Task<ApiClient> SignedInAsync(ServerFactory factory, string role = Roles.Admin, Guid? tenantId = null)
    {
        var user = await TestUsers.CreateAsync(factory, role, tenantId: tenantId);
        var client = ApiClient.ForUrl(new Uri($"http://127.0.0.1:{factory.HttpPort}"));
        await client.SignInAsync(user);
        return client;
    }

    private static async Task<AsyncDuplexStreamingCall<AgentMessage, ServerMessage>> OpenAsync(AgentChannelClient client)
    {
        var call = client.Gateway.Connect(cancellationToken: Ct);
        await call.RequestStream.WriteAsync(new AgentMessage { Hello = NewHello() }, Ct);
        (await call.ResponseStream.MoveNext(Ct)).Should().BeTrue();
        call.ResponseStream.Current.PayloadCase.Should().Be(ServerMessage.PayloadOneofCase.Welcome);
        return call;
    }

    private static async Task<RpcException> EndOfStreamAsync(AsyncDuplexStreamingCall<AgentMessage, ServerMessage> call, TimeSpan within)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cts.CancelAfter(within);
        var read = async () =>
        {
            while (await call.ResponseStream.MoveNext(cts.Token))
            {
            }
        };
        return (await read.Should().ThrowAsync<RpcException>()).Which;
    }

    private static async Task<T> InTenantAsync<T>(ServerFactory factory, Func<BackupHubDbContext, Task<T>> query, Guid? tenantId = null)
    {
        await using var scope = TestTenants.Scope(factory, tenantId);
        return await query(scope.ServiceProvider.GetRequiredService<BackupHubDbContext>());
    }

    private static async Task EventuallyAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            DateTime.UtcNow.Should().BeBefore(deadline, "the condition should be met within 10 s");
            await Task.Delay(50, Ct);
        }
    }

    private static void ShouldBe(SseEvent sseEvent, Guid agentId, string state)
    {
        sseEvent.Type.Should().Be("agent");
        sseEvent.Json.GetProperty("agentId").GetGuid().Should().Be(agentId);
        sseEvent.Json.GetProperty("state").GetString().Should().Be(state);
        sseEvent.Json.TryGetProperty("tenantId", out _).Should().BeFalse("the tenant is never sent to the browser");
    }

    [Fact]
    public async Task Revoke_ClosesTheStreamAtOnce_RevokesTheCertificates_AndRefusesReconnection()
    {
        await using var factory = await StartAsync(postgres);
        using var agent = await EnrolledTestAgent.EnrollAsync(factory);
        using var admin = await SignedInAsync(factory);
        await using var events = await SseTestClient.OpenAsync(admin);
        using var client = agent.Connect(factory);
        using var call = await OpenAsync(client);
        ShouldBe(await events.NextAsync(), agent.AgentId, "online");

        using (var revoke = await admin.PostAsync($"/api/v1/agents/{agent.AgentId}/revoke", new { code = admin.Code() }))
        {
            revoke.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        var ended = await EndOfStreamAsync(call, TimeSpan.FromSeconds(2));
        ended.StatusCode.Should().Be(StatusCode.Unauthenticated);
        ended.Status.Detail.Should().Be(AgentGatewayGrpcService.RevokedMessage);
        var received = new[] { await events.NextAsync(), await events.NextAsync() };
        received.Select(e => e.Json.GetProperty("state").GetString()).Should().BeEquivalentTo("revoked", "offline");
        await EventuallyAsync(() => !factory.Services.GetRequiredService<IConnectedAgents>().IsConnected(agent.AgentId));

        (await InTenantAsync(factory, db => db.Agents.AsNoTracking().SingleAsync(a => a.Id == agent.AgentId, Ct))).Status.Should().Be(AgentStatus.Revoked);
        (await InTenantAsync(factory, db => db.AgentCertificates.AsNoTracking().Where(c => c.AgentId == agent.AgentId).ToListAsync(Ct)))
            .Should().NotBeEmpty().And.OnlyContain(c => c.IsRevoked);
        var audit = await InTenantAsync(factory, db => db.AuditEntries.AsNoTracking().SingleAsync(e => e.Action == AuditAction.AgentRevoked, Ct));
        audit.AgentId.Should().Be(agent.AgentId);
        audit.UserId.Should().NotBeNull();
        System.Text.Json.JsonDocument.Parse(audit.Details!).RootElement.GetProperty("certificates").GetString().Should().Be("1");

        using var again = agent.Connect(factory);
        using var refused = again.Gateway.Connect(cancellationToken: Ct);
        var reconnect = async () =>
        {
            await refused.RequestStream.WriteAsync(new AgentMessage { Hello = NewHello() }, Ct);
            await refused.ResponseStream.MoveNext(Ct);
        };
        (await reconnect.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.Unauthenticated);
    }

    [Fact]
    public async Task Revoke_Again_ChangesNothing()
    {
        await using var factory = await StartAsync(postgres);
        using var agent = await EnrolledTestAgent.EnrollAsync(factory);
        using var admin = await SignedInAsync(factory);

        foreach (var _ in Enumerable.Range(0, 2))
        {
            using var revoke = await admin.PostAsync($"/api/v1/agents/{agent.AgentId}/revoke", new { code = admin.Code() });
            revoke.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        (await InTenantAsync(factory, db => db.AuditEntries.CountAsync(e => e.Action == AuditAction.AgentRevoked, Ct))).Should().Be(1);
    }

    [Fact]
    public async Task Revoke_AgentOfAnotherTenantOrUnknown_IsNotFound()
    {
        await using var factory = await StartAsync(postgres);
        var other = await TestTenants.CreateAsync(factory, "other");
        using var theirs = await EnrolledTestAgent.EnrollAsync(factory, other);
        using var admin = await SignedInAsync(factory);
        using var client = theirs.Connect(factory);
        using var call = await OpenAsync(client);

        using (var revoke = await admin.PostAsync($"/api/v1/agents/{theirs.AgentId}/revoke", new { code = admin.Code() }))
        {
            revoke.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        using (var unknown = await admin.PostAsync($"/api/v1/agents/{Guid.NewGuid()}/revoke", new { code = admin.Code() }))
        {
            unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        (await InTenantAsync(factory, db => db.Agents.AsNoTracking().SingleAsync(a => a.Id == theirs.AgentId, Ct), other)).Status.Should().Be(AgentStatus.Active);
        factory.Services.GetRequiredService<IConnectedAgents>().IsConnected(theirs.AgentId).Should().BeTrue();
    }

    [Fact]
    public async Task Revoke_AsViewer_IsForbidden_AndWithoutAntiforgery_IsRefused()
    {
        await using var factory = await StartAsync(postgres);
        using var agent = await EnrolledTestAgent.EnrollAsync(factory);
        using var viewer = await SignedInAsync(factory, Roles.Viewer);
        using var admin = await SignedInAsync(factory);
        admin.Xsrf.SendToken = false;

        using (var forbidden = await viewer.PostAsync($"/api/v1/agents/{agent.AgentId}/revoke", new { code = viewer.Code() }))
        {
            forbidden.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        using (var noToken = await admin.PostAsync($"/api/v1/agents/{agent.AgentId}/revoke", new { code = admin.Code() }))
        {
            noToken.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        (await InTenantAsync(factory, db => db.Agents.AsNoTracking().SingleAsync(a => a.Id == agent.AgentId, Ct))).Status.Should().Be(AgentStatus.Active);
    }

    [Fact]
    public async Task SilentStream_IsClosed_AndTheAgentGoesOffline()
    {
        await using var factory = await StartAsync(postgres, new()
        {
            ["BackupHub:Agents:HeartbeatInterval"] = "00:00:05",
            ["BackupHub:Agents:OfflineAfter"] = "00:00:06",
        });
        using var agent = await EnrolledTestAgent.EnrollAsync(factory);
        using var reader = await SignedInAsync(factory, Roles.Viewer);
        await using var events = await SseTestClient.OpenAsync(reader);
        using var client = agent.Connect(factory);
        using var call = await OpenAsync(client);
        ShouldBe(await events.NextAsync(), agent.AgentId, "online");

        // No heartbeat: the connection stays open (as after a power cut), only the server can notice.
        var ended = await EndOfStreamAsync(call, TimeSpan.FromSeconds(15));

        ended.StatusCode.Should().Be(StatusCode.Unavailable);
        ShouldBe(await events.NextAsync(timeout: TimeSpan.FromSeconds(5)), agent.AgentId, "offline");
        factory.Services.GetRequiredService<IConnectedAgents>().IsConnected(agent.AgentId).Should().BeFalse();
    }

    [Fact]
    public async Task Heartbeats_KeepTheStreamOpenPastTheOfflineDelay()
    {
        await using var factory = await StartAsync(postgres, new()
        {
            ["BackupHub:Agents:HeartbeatInterval"] = "00:00:05",
            ["BackupHub:Agents:OfflineAfter"] = "00:00:06",
        });
        using var agent = await EnrolledTestAgent.EnrollAsync(factory);
        using var client = agent.Connect(factory);
        using var call = await OpenAsync(client);

        for (var i = 0; i < 4; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), Ct);
            await call.RequestStream.WriteAsync(new AgentMessage { Heartbeat = new Heartbeat() }, Ct);
        }

        factory.Services.GetRequiredService<IConnectedAgents>().IsConnected(agent.AgentId).Should().BeTrue();
    }

    [Fact]
    public async Task Events_WithoutSession_AreUnauthorized()
    {
        await using var factory = await StartAsync(postgres);
        using var anonymous = ApiClient.ForUrl(new Uri($"http://127.0.0.1:{factory.HttpPort}"));

        using var response = await anonymous.GetAsync("/api/v1/events");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Events_AreThoseOfTheSessionsTenantOnly()
    {
        await using var factory = await StartAsync(postgres);
        var other = await TestTenants.CreateAsync(factory, "other");
        using var mine = await EnrolledTestAgent.EnrollAsync(factory);
        using var theirs = await EnrolledTestAgent.EnrollAsync(factory, other);
        using var reader = await SignedInAsync(factory, Roles.Viewer);
        await using var events = await SseTestClient.OpenAsync(reader);

        events.Response.Content.Headers.ContentType!.MediaType.Should().Be("text/event-stream");
        events.Response.Headers.CacheControl!.NoStore.Should().BeTrue();

        using (var theirClient = theirs.Connect(factory))
        using (var theirCall = await OpenAsync(theirClient))
        {
            await theirCall.RequestStream.CompleteAsync();
            await EventuallyAsync(() => !factory.Services.GetRequiredService<IConnectedAgents>().IsConnected(theirs.AgentId));
        }

        using var myClient = mine.Connect(factory);
        using (var myCall = await OpenAsync(myClient))
        {
            ShouldBe(await events.NextAsync(), mine.AgentId, "online");
            await myCall.RequestStream.CompleteAsync();
            ShouldBe(await events.NextAsync(), mine.AgentId, "offline");
        }

        (await events.CollectAsync(TimeSpan.FromMilliseconds(500))).Should().BeEmpty();
    }

    [Fact]
    public async Task Events_StreamEndsAfterItsLifetime()
    {
        await using var factory = await StartAsync(postgres, new() { ["BackupHub:Ui:EventsStreamLifetime"] = "00:00:02" });
        using var reader = await SignedInAsync(factory, Roles.Viewer);
        await using var events = await SseTestClient.OpenAsync(reader);

        var ended = await Task.WhenAny(events.Ended, Task.Delay(TimeSpan.FromSeconds(10), Ct));

        ended.Should().BeSameAs(events.Ended);
    }

    [Fact]
    public async Task Events_StreamsPerUserAreLimited()
    {
        await using var factory = await StartAsync(postgres, new() { ["BackupHub:Ui:EventsStreamsPerUser"] = "2" });
        using var reader = await SignedInAsync(factory, Roles.Viewer);
        await using var first = await SseTestClient.OpenAsync(reader);
        var second = await SseTestClient.OpenAsync(reader);

        using (var third = await reader.Http.GetAsync(new Uri("/api/v1/events", UriKind.Relative), HttpCompletionOption.ResponseHeadersRead, Ct))
        {
            third.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        }

        await second.DisposeAsync();
        var reopened = false;
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!reopened)
        {
            DateTime.UtcNow.Should().BeBefore(deadline);
            using var attempt = await reader.Http.GetAsync(new Uri("/api/v1/events", UriKind.Relative), HttpCompletionOption.ResponseHeadersRead, Ct);
            reopened = attempt.StatusCode == HttpStatusCode.OK;
            if (!reopened)
            {
                await Task.Delay(100, Ct);
            }
        }
    }
}
