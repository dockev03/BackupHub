using BackupHub.Contracts.V1;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Security;
using BackupHub.Server.IntegrationTests.Infrastructure;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static BackupHub.Server.IntegrationTests.Infrastructure.JobTestKit;

namespace BackupHub.Server.IntegrationTests;

/// <summary>
/// Phase 04, sub-step 04b: <c>GetJobSecrets</c> gives what restic needs for a job of the agent named by the
/// certificate, and nothing to any other agent or tenant (S5, S19). Every call is audited without a secret.
/// </summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class JobSecretsTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<GetJobSecretsResponse> SecretsAsync(AgentChannelClient client, object jobId, object? runId = null) =>
        client.Gateway.GetJobSecretsAsync(
            new GetJobSecretsRequest { JobId = jobId.ToString(), RunId = (runId ?? Guid.NewGuid()).ToString() },
            cancellationToken: Ct).ResponseAsync;

    private static async Task<StatusCode> RefusalAsync(Func<Task> call) => (await call.Should().ThrowAsync<RpcException>()).Which.StatusCode;

    [Fact]
    public async Task TheAgentOfTheJob_GetsThePasswordTheRemoteAndTheRepository()
    {
        await using var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        using var _admin = admin;
        using var agent = await AgentAsync(factory);
        var destination = await DestinationAsync(admin, rootFolder: "Sauvegardes");
        var created = await JobAsync(admin, agent.AgentId, destination);
        var jobId = created.GetProperty("job").GetProperty("id").GetGuid();
        var password = created.GetProperty("repository").GetProperty("password").GetString()!;
        using var client = agent.Connect(factory);
        var runId = Guid.NewGuid();

        var secrets = await SecretsAsync(client, jobId, runId);

        secrets.ResticPassword.Should().Be(password);
        secrets.Repository.Should().Be($"rclone:bhgdrive:Sauvegardes/{agent.AgentId:D}");
        secrets.RcloneEnv.Should().ContainKey("RCLONE_CONFIG_BHGDRIVE_TYPE").WhoseValue.Should().Be("drive");
        secrets.RcloneEnv["RCLONE_CONFIG_BHGDRIVE_CLIENT_ID"].Should().Be(ClientId);
        secrets.RcloneEnv["RCLONE_CONFIG_BHGDRIVE_CLIENT_SECRET"].Should().Be(ClientSecret);
        secrets.RcloneEnv["RCLONE_CONFIG_BHGDRIVE_SCOPE"].Should().Be("drive.file");
        secrets.RcloneEnv["RCLONE_CONFIG_BHGDRIVE_TOKEN"].Should().Contain(RefreshToken);
        secrets.RcloneEnv.Keys.Should().OnlyContain(k => k.StartsWith("RCLONE_CONFIG_BHGDRIVE_", StringComparison.Ordinal));

        var audit = (await AuditAsync(factory, AuditAction.JobSecretsIssued)).Single();
        audit.Success.Should().BeTrue();
        audit.AgentId.Should().Be(agent.AgentId);
        audit.GetDetails()["runId"].Should().Be(runId.ToString());
        audit.Details.Should().NotContain(password).And.NotContain(RefreshToken).And.NotContain(ClientSecret);
        factory.Logs.AllMessages.Should().NotContain(m =>
            m.Contains(password, StringComparison.Ordinal) || m.Contains(RefreshToken, StringComparison.Ordinal) || m.Contains(ClientSecret, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnotherAgent_AnUnknownJob_OrAnotherTenant_AreDeniedAlike()
    {
        await using var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        using var _admin = admin;
        using var owner = await AgentAsync(factory, hostname: "owner");
        using var neighbour = await AgentAsync(factory, hostname: "neighbour");
        var destination = await DestinationAsync(admin);
        var jobId = (await JobAsync(admin, owner.AgentId, destination)).GetProperty("job").GetProperty("id").GetGuid();
        var otherTenant = await TestTenants.CreateAsync(factory, "autre");
        using var foreign = await AgentAsync(factory, tenantId: otherTenant, hostname: "foreign");

        using (var client = neighbour.Connect(factory))
        {
            (await RefusalAsync(() => SecretsAsync(client, jobId))).Should().Be(StatusCode.PermissionDenied);
            (await RefusalAsync(() => SecretsAsync(client, Guid.NewGuid()))).Should().Be(StatusCode.PermissionDenied);
        }

        using (var client = foreign.Connect(factory))
        {
            (await RefusalAsync(() => SecretsAsync(client, jobId))).Should().Be(StatusCode.PermissionDenied);
        }

        var refused = await AuditAsync(factory, AuditAction.JobSecretsIssued);
        refused.Should().HaveCount(2).And.OnlyContain(e => !e.Success && e.GetDetails()["reason"] == "not_this_agent_job");
        (await AuditAsync(factory, AuditAction.JobSecretsIssued, otherTenant)).Should().ContainSingle().Which.Success.Should().BeFalse();
    }

    [Fact]
    public async Task MalformedIds_AreInvalid()
    {
        await using var factory = await StartAsync(postgres);
        using var agent = await AgentAsync(factory);
        using var client = agent.Connect(factory);

        (await RefusalAsync(() => SecretsAsync(client, "not-a-guid"))).Should().Be(StatusCode.InvalidArgument);
        (await RefusalAsync(() => SecretsAsync(client, Guid.NewGuid(), "run"))).Should().Be(StatusCode.InvalidArgument);
    }

    [Fact]
    public async Task WithoutCertificate_IsUnauthenticated()
    {
        await using var factory = await StartAsync(postgres);
        using var enrolled = await EnrolledTestAgent.EnrollAsync(factory);
        using var anonymous = AgentChannelClient.Create("127.0.0.1", factory.AgentsPort, enrolled.CaFingerprint);

        (await RefusalAsync(() => SecretsAsync(anonymous, Guid.NewGuid()))).Should().Be(StatusCode.Unauthenticated);
    }

    [Fact]
    public async Task ARevokedAgent_IsUnauthenticated()
    {
        await using var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        using var _admin = admin;
        using var agent = await AgentAsync(factory);
        var destination = await DestinationAsync(admin);
        var jobId = (await JobAsync(admin, agent.AgentId, destination)).GetProperty("job").GetProperty("id").GetGuid();
        (await admin.PostAsync($"/api/v1/agents/{agent.AgentId}/revoke", new { code = admin.Code() })).StatusCode.Should().Be(System.Net.HttpStatusCode.NoContent);
        using var client = agent.Connect(factory);

        (await RefusalAsync(() => SecretsAsync(client, jobId))).Should().Be(StatusCode.Unauthenticated);
    }

    [Fact]
    public async Task ADestinationThatLostItsToken_IsAFailedPrecondition()
    {
        await using var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        using var _admin = admin;
        using var agent = await AgentAsync(factory);
        var destination = await DestinationAsync(admin);
        var jobId = (await JobAsync(admin, agent.AgentId, destination)).GetProperty("job").GetProperty("id").GetGuid();
        await using (var scope = TestTenants.Scope(factory))
        {
            var db = scope.ServiceProvider.GetRequiredService<BackupHub.Infrastructure.Persistence.BackupHubDbContext>();
            var stored = await db.Destinations.SingleAsync(d => d.Id == destination, Ct);
            stored.SetConfiguration(stored.EncryptedRcloneConfig, connected: false, DateTimeOffset.UtcNow);
            await db.SaveChangesAsync(Ct);
        }

        using var client = agent.Connect(factory);

        (await RefusalAsync(() => SecretsAsync(client, jobId))).Should().Be(StatusCode.FailedPrecondition);
        (await AuditAsync(factory, AuditAction.JobSecretsIssued)).Single().GetDetails()["reason"].Should().Be("destination_unusable");
    }
}
