using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BackupHub.Application.Destinations;
using BackupHub.Contracts.V1;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Destinations;
using BackupHub.Domain.Security;
using BackupHub.Infrastructure.Persistence;
using BackupHub.Server.IntegrationTests.Infrastructure;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BackupHub.Server.IntegrationTests;

/// <summary>
/// Phase 04, sub-step 04a-2: <c>POST /api/v1/destinations/{id}/test?agentId=</c> against a stand-in agent. The request
/// on the stream names the destination only; the agent then gets the secrets once with <c>GetDestinationSecrets</c>,
/// while the test waits (S5). Every outcome has its HTTP answer; tests and secret requests are audited.
/// </summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class DestinationTestEndpointTests(PostgresFixture postgres)
{
    private const string ClientId = "1234-abc.apps.googleusercontent.com";
    private const string ClientSecret = "GOCSPX-super-secret-value";
    private const string AccessToken = "ya29.pasted-access";
    private const string RefreshToken = "1//pasted-refresh";

    private static readonly string PastedToken =
        $$"""{"access_token":"{{AccessToken}}","token_type":"Bearer","refresh_token":"{{RefreshToken}}","expiry":"2099-01-01T00:00:00Z"}""";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<ServerFactory> StartAsync(PostgresFixture postgres)
    {
        var factory = await ServerFactory.CreateAsync(postgres, new Dictionary<string, string?>
        {
            ["BackupHub:Ui:AllowInsecureHttp"] = "true",
            ["BackupHub:Ui:HttpsPort"] = string.Empty,
        });
        factory.StartKestrel();
        return factory;
    }

    private static async Task<ApiClient> SignedInAsync(ServerFactory factory, string role = Roles.Admin)
    {
        var user = await TestUsers.CreateAsync(factory, role);
        var client = ApiClient.ForUrl(new Uri($"http://127.0.0.1:{factory.HttpPort}"));
        await client.SignInAsync(user);
        return client;
    }

    private static async Task<Guid> DestinationAsync(ApiClient admin, bool connected = true, string name = "Drive")
    {
        using var created = await admin.PostAsync("/api/v1/destinations", new { name, clientId = ClientId, clientSecret = ClientSecret });
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var id = (await JsonOf(created)).GetProperty("id").GetGuid();
        if (connected)
        {
            using var token = await admin.SendAsync(HttpMethod.Put, $"/api/v1/destinations/{id}/token", new { token = PastedToken });
            token.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        return id;
    }

    private static string Url(Guid destinationId, Guid? agentId) =>
        $"/api/v1/destinations/{destinationId}/test" + (agentId is { } agent ? $"?agentId={agent}" : string.Empty);

    private static async Task<JsonElement> JsonOf(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    private static async Task<string?> CodeOf(HttpResponseMessage response) =>
        (await JsonOf(response)).TryGetProperty("code", out var code) ? code.GetString() : null;

    private static async Task<List<AuditEntry>> AuditAsync(ServerFactory factory, AuditAction action)
    {
        await using var scope = TestTenants.Scope(factory);
        var db = scope.ServiceProvider.GetRequiredService<BackupHubDbContext>();
        return await db.AuditEntries.AsNoTracking().Where(e => e.Action == action).OrderBy(e => e.Id).ToListAsync(Ct);
    }

    private static Task<GetDestinationSecretsResponse> SecretsAsync(FakeAgent agent, Guid destinationId, string correlationId) =>
        agent.Gateway.GetDestinationSecretsAsync(
            new GetDestinationSecretsRequest { DestinationId = destinationId.ToString(), CorrelationId = correlationId },
            cancellationToken: Ct).ResponseAsync;

    [Fact]
    public async Task Test_IsForAdministrators()
    {
        await using var factory = await StartAsync(postgres);
        using var viewer = await SignedInAsync(factory, Roles.Viewer);
        using var anonymous = ApiClient.ForUrl(new Uri($"http://127.0.0.1:{factory.HttpPort}"));
        await anonymous.FetchXsrfTokenAsync();

        (await viewer.PostAsync(Url(Guid.NewGuid(), Guid.NewGuid()))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await anonymous.PostAsync(Url(Guid.NewGuid(), Guid.NewGuid()))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Test_RefusesWhatCannotBeTested_WithoutReachingTheAgent()
    {
        await using var factory = await StartAsync(postgres);
        using var enrolled = await EnrolledTestAgent.EnrollAsync(factory);
        var otherTenant = await TestTenants.CreateAsync(factory, "second");
        using var stranger = await EnrolledTestAgent.EnrollAsync(factory, otherTenant);
        Guid foreignDestination;
        await using (var scope = TestTenants.Scope(factory, otherTenant))
        {
            var created = await scope.ServiceProvider.GetRequiredService<IDestinations>().CreateAsync("Autre", null, ClientId, ClientSecret, Guid.NewGuid(), Ct);
            foreignDestination = created.Destination!.Id;
        }

        await using var agent = await FakeAgent.ConnectAsync(factory, enrolled);
        using var admin = await SignedInAsync(factory);
        var connected = await DestinationAsync(admin);
        var pending = await DestinationAsync(admin, connected: false, name: "Pending");

        using (var response = await admin.PostAsync(Url(connected, null)))
        {
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        foreach (var (destination, agentId, status, code) in new[]
        {
            (Guid.NewGuid(), enrolled.AgentId, HttpStatusCode.NotFound, "destination_not_found"),
            (foreignDestination, enrolled.AgentId, HttpStatusCode.NotFound, "destination_not_found"),
            (connected, Guid.NewGuid(), HttpStatusCode.NotFound, "agent_not_found"),
            (connected, stranger.AgentId, HttpStatusCode.NotFound, "agent_not_found"),
            (pending, enrolled.AgentId, HttpStatusCode.Conflict, "destination_not_connected"),
        })
        {
            using var response = await admin.PostAsync(Url(destination, agentId));
            response.StatusCode.Should().Be(status);
            (await CodeOf(response)).Should().Be(code);
        }

        await agent.ShouldHaveReceivedNothingAsync("nothing could be tested");
        (await AuditAsync(factory, AuditAction.DestinationTested)).Should().BeEmpty();
    }

    [Fact]
    public async Task Test_OfflineAgent_IsConflict_AndNotAudited()
    {
        await using var factory = await StartAsync(postgres);
        using var enrolled = await EnrolledTestAgent.EnrollAsync(factory);
        using var admin = await SignedInAsync(factory);
        var destination = await DestinationAsync(admin);

        using var response = await admin.PostAsync(Url(destination, enrolled.AgentId));

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await CodeOf(response)).Should().Be("agent_offline");
        (await AuditAsync(factory, AuditAction.DestinationTested)).Should().BeEmpty();
    }

    [Fact]
    public async Task Test_SendsTheIdOnly_GrantsTheSecretsOnce_AndSucceeds()
    {
        await using var factory = await StartAsync(postgres);
        using var enrolled = await EnrolledTestAgent.EnrollAsync(factory);
        await using var agent = await FakeAgent.ConnectAsync(factory, enrolled);
        using var admin = await SignedInAsync(factory);
        var destination = await DestinationAsync(admin);

        var request = admin.PostAsync(Url(destination, enrolled.AgentId));
        var sent = await agent.NextRequestAsync(ServerMessage.PayloadOneofCase.TestDestination);
        sent.TestDestination.DestinationId.Should().Be(destination.ToString());
        sent.ToString().Should().NotContainAny(ClientSecret, AccessToken, RefreshToken);

        var secrets = await SecretsAsync(agent, destination, sent.CorrelationId);
        secrets.Remote.Should().Be("bhgdrive:");
        secrets.RcloneEnv.Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["RCLONE_CONFIG_BHGDRIVE_TYPE"] = "drive",
            ["RCLONE_CONFIG_BHGDRIVE_CLIENT_ID"] = ClientId,
            ["RCLONE_CONFIG_BHGDRIVE_CLIENT_SECRET"] = ClientSecret,
            ["RCLONE_CONFIG_BHGDRIVE_SCOPE"] = "drive.file",
            ["RCLONE_CONFIG_BHGDRIVE_TOKEN"] = secrets.RcloneEnv["RCLONE_CONFIG_BHGDRIVE_TOKEN"],
        });
        using (var token = JsonDocument.Parse(secrets.RcloneEnv["RCLONE_CONFIG_BHGDRIVE_TOKEN"]))
        {
            token.RootElement.GetProperty("refresh_token").GetString().Should().Be(RefreshToken);
        }

        var again = () => SecretsAsync(agent, destination, sent.CorrelationId);
        (await again.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.PermissionDenied);

        await agent.AnswerAsync(new CommandResponse { CorrelationId = sent.CorrelationId, Status = ResponseStatus.Ok, Ack = new Ack() });
        using var response = await request;
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = await JsonOf(response);
        json.GetProperty("succeeded").GetBoolean().Should().BeTrue();
        json.GetProperty("code").GetString().Should().Be("ok");
        json.GetProperty("durationMs").GetInt64().Should().BeGreaterThanOrEqualTo(0);

        var tested = (await AuditAsync(factory, AuditAction.DestinationTested)).Should().ContainSingle().Subject;
        tested.Success.Should().BeTrue();
        tested.AgentId.Should().Be(enrolled.AgentId);
        tested.UserId.Should().NotBeNull();
        tested.Target.Should().Be("Drive");
        var issued = await AuditAsync(factory, AuditAction.DestinationSecretsIssued);
        issued.Select(e => e.Success).Should().Equal(true, false);
        issued.Should().OnlyContain(e => e.AgentId == enrolled.AgentId && e.Target == destination.ToString());

        factory.Logs.AllMessages.Should().NotContain(m => m.Contains(ClientSecret) || m.Contains(AccessToken) || m.Contains(RefreshToken));
    }

    [Fact]
    public async Task Test_DestinationError_IsAFailedTest_WithTheAgentsMessage()
    {
        await using var factory = await StartAsync(postgres);
        using var enrolled = await EnrolledTestAgent.EnrollAsync(factory);
        await using var agent = await FakeAgent.ConnectAsync(factory, enrolled);
        using var admin = await SignedInAsync(factory);
        var destination = await DestinationAsync(admin);

        var request = admin.PostAsync(Url(destination, enrolled.AgentId));
        var sent = await agent.NextRequestAsync(ServerMessage.PayloadOneofCase.TestDestination);
        await agent.AnswerAsync(new CommandResponse { CorrelationId = sent.CorrelationId, Status = ResponseStatus.ErrorDestination, Message = "invalid_grant" });

        using var response = await request;
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = await JsonOf(response);
        json.GetProperty("succeeded").GetBoolean().Should().BeFalse();
        json.GetProperty("code").GetString().Should().Be("destination_error");
        json.GetProperty("message").GetString().Should().Be("invalid_grant");
        (await AuditAsync(factory, AuditAction.DestinationTested)).Should().ContainSingle().Which.Success.Should().BeFalse();
    }

    [Theory]
    [InlineData(ResponseStatus.ErrorInternal, HttpStatusCode.BadGateway, "agent_error")]
    [InlineData(ResponseStatus.ErrorUnsupported, HttpStatusCode.BadGateway, "agent_error")]
    [InlineData(ResponseStatus.ErrorBusy, HttpStatusCode.ServiceUnavailable, "agent_busy")]
    public async Task Test_AgentThatCannotRunIt_HasItsHttpCode(ResponseStatus status, HttpStatusCode expected, string code)
    {
        await using var factory = await StartAsync(postgres);
        using var enrolled = await EnrolledTestAgent.EnrollAsync(factory);
        await using var agent = await FakeAgent.ConnectAsync(factory, enrolled);
        using var admin = await SignedInAsync(factory);
        var destination = await DestinationAsync(admin);

        var request = admin.PostAsync(Url(destination, enrolled.AgentId));
        var sent = await agent.NextRequestAsync(ServerMessage.PayloadOneofCase.TestDestination);
        await agent.AnswerAsync(new CommandResponse { CorrelationId = sent.CorrelationId, Status = status, Message = "rclone is not installed next to the agent." });

        using var response = await request;
        response.StatusCode.Should().Be(expected);
        (await CodeOf(response)).Should().Be(code);
    }

    [Fact]
    public async Task Test_AnAckToAListing_OrAListingToATest_IsUnreadable()
    {
        await using var factory = await StartAsync(postgres);
        using var enrolled = await EnrolledTestAgent.EnrollAsync(factory);
        await using var agent = await FakeAgent.ConnectAsync(factory, enrolled);
        using var admin = await SignedInAsync(factory);
        var destination = await DestinationAsync(admin);

        var request = admin.PostAsync(Url(destination, enrolled.AgentId));
        var sent = await agent.NextRequestAsync(ServerMessage.PayloadOneofCase.TestDestination);
        await agent.AnswerAsync(new CommandResponse { CorrelationId = sent.CorrelationId, Status = ResponseStatus.Ok, Directory = new Contracts.V1.DirectoryListing() });

        using var response = await request;
        response.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        (await CodeOf(response)).Should().Be("agent_error");
    }

    [Fact]
    public async Task GetDestinationSecrets_WithoutAPendingTest_IsRefused_AndAudited()
    {
        await using var factory = await StartAsync(postgres);
        using var enrolled = await EnrolledTestAgent.EnrollAsync(factory);
        using var other = await EnrolledTestAgent.EnrollAsync(factory, hostname: "vps-02");
        await using var agent = await FakeAgent.ConnectAsync(factory, enrolled);
        await using var otherAgent = await FakeAgent.ConnectAsync(factory, other);
        using var admin = await SignedInAsync(factory);
        var destination = await DestinationAsync(admin);

        // No test at all.
        var none = () => SecretsAsync(agent, destination, "0123456789abcdef0123456789abcdef");
        (await none.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.PermissionDenied);

        // A test sent to the first agent grants nothing to another agent, nor for another destination.
        var request = admin.PostAsync(Url(destination, enrolled.AgentId));
        var sent = await agent.NextRequestAsync(ServerMessage.PayloadOneofCase.TestDestination);
        var stolen = () => SecretsAsync(otherAgent, destination, sent.CorrelationId);
        (await stolen.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.PermissionDenied);
        var otherDestination = () => SecretsAsync(agent, Guid.NewGuid(), sent.CorrelationId);
        (await otherDestination.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.PermissionDenied);

        // Malformed.
        var malformed = () => agent.Gateway.GetDestinationSecretsAsync(
            new GetDestinationSecretsRequest { DestinationId = "x", CorrelationId = sent.CorrelationId }, cancellationToken: Ct).ResponseAsync;
        (await malformed.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.InvalidArgument);

        // The first agent still gets them: the refused attempts consumed nothing.
        (await SecretsAsync(agent, destination, sent.CorrelationId)).RcloneEnv.Should().NotBeEmpty();
        await agent.AnswerAsync(new CommandResponse { CorrelationId = sent.CorrelationId, Status = ResponseStatus.Ok, Ack = new Ack() });
        (await request).StatusCode.Should().Be(HttpStatusCode.OK);

        var issued = await AuditAsync(factory, AuditAction.DestinationSecretsIssued);
        issued.Select(e => e.Success).Should().Equal(false, false, false, true);
        issued[0].GetDetails()["reason"].Should().Be("no_pending_test");
    }

    [Fact]
    public async Task GetDestinationSecrets_WithoutCertificate_IsUnauthenticated()
    {
        await using var factory = await StartAsync(postgres);
        using var enrolled = await EnrolledTestAgent.EnrollAsync(factory);
        using var anonymous = AgentChannelClient.Create("127.0.0.1", factory.AgentsPort, enrolled.CaFingerprint);

        var act = () => anonymous.Gateway.GetDestinationSecretsAsync(
            new GetDestinationSecretsRequest { DestinationId = Guid.NewGuid().ToString(), CorrelationId = "c" }, cancellationToken: Ct).ResponseAsync;

        (await act.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.Unauthenticated);
    }
}
