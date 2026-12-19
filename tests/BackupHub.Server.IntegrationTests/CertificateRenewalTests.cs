using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BackupHub.Contracts;
using BackupHub.Contracts.V1;
using BackupHub.Domain.Agents;
using BackupHub.Domain.Audit;
using BackupHub.Infrastructure.Agents;
using BackupHub.Infrastructure.Persistence;
using BackupHub.Server.IntegrationTests.Infrastructure;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace BackupHub.Server.IntegrationTests;

/// <summary>
/// Phase 02, sub-step 02b-2a: <c>RenewCertificate</c> within the renewal window, for a new key; the previous
/// certificate is refused once the new one is used; an unused successor is dropped (SECURITY.md S3, S19).
/// </summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class CertificateRenewalTests(PostgresFixture postgres)
{
    private const string ClientAuthenticationOid = "1.3.6.1.5.5.7.3.2";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Hello NewHello() => new()
    {
        ProtocolVersion = AgentProtocol.Version,
        Info = new AgentInfo { Hostname = "vps-01", Os = "linux", OsVersion = "Debian 13", Arch = "x64", AgentVersion = "0.2.1" },

        // Schedule up to date: no SyncSchedule races the end of these short calls (05a-1).
        ScheduleRevision = FakeAgent.NoJobsScheduleRevision,
    };

    /// <summary>Certificates of one hour; the window of 30 min makes them due only after 30 min.</summary>
    private static async Task<ServerFactory> StartAsync(PostgresFixture postgres)
    {
        var factory = await ServerFactory.CreateAsync(postgres, new Dictionary<string, string?>
        {
            ["BackupHub:Agents:CertificateLifetime"] = "01:00:00",
            ["BackupHub:Agents:CertificateRenewalWindow"] = "00:30:00",
        });
        factory.StartKestrel();
        return factory;
    }

    /// <summary>Widens the window past the lifetime, as if the certificates had aged: every certificate is due.</summary>
    private static void MakeEveryCertificateDue(ServerFactory factory) =>
        factory.Services.GetRequiredService<IOptions<AgentsOptions>>().Value.CertificateRenewalWindow = TimeSpan.FromDays(1);

    private static async Task<X509Certificate2> RenewAsync(EnrolledTestAgent agent, ServerFactory factory, X509Certificate2? presented = null)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var csr = new CertificateRequest("CN=agent", key, HashAlgorithmName.SHA256).CreateSigningRequest();
        using var client = agent.Connect(factory, presented);
        var response = await client.Gateway.RenewCertificateAsync(new RenewCertificateRequest { CsrDer = ByteString.CopyFrom(csr) }, cancellationToken: Ct);
        return EnrolledTestAgent.WithKey(response.CertificateDer.ToByteArray(), key);
    }

    private static async Task<RpcException> RenewRefusedAsync(AgentChannelClient client, byte[] csr)
    {
        var call = async () => await client.Gateway.RenewCertificateAsync(new RenewCertificateRequest { CsrDer = ByteString.CopyFrom(csr) }, cancellationToken: Ct);
        return (await call.Should().ThrowAsync<RpcException>()).Which;
    }

    /// <summary>Opens <c>Connect</c> with the certificate and returns the <c>Welcome</c>, or the refusal.</summary>
    private static async Task<(Welcome? Welcome, StatusCode? Refusal)> HelloAsync(EnrolledTestAgent agent, ServerFactory factory, X509Certificate2 certificate)
    {
        using var client = agent.Connect(factory, certificate);
        using var call = client.Gateway.Connect(cancellationToken: Ct);
        try
        {
            await call.RequestStream.WriteAsync(new AgentMessage { Hello = NewHello() }, Ct);
            (await call.ResponseStream.MoveNext(Ct)).Should().BeTrue();
            var welcome = call.ResponseStream.Current.Welcome;
            await call.RequestStream.CompleteAsync();
            while (await call.ResponseStream.MoveNext(Ct))
            {
            }

            return (welcome, null);
        }
        catch (RpcException e)
        {
            return (null, e.StatusCode);
        }
    }

    private static async Task<List<AgentCertificate>> CertificatesAsync(ServerFactory factory, Guid agentId)
    {
        await using var scope = TestTenants.Scope(factory);
        return await scope.ServiceProvider.GetRequiredService<BackupHubDbContext>().AgentCertificates.AsNoTracking()
            .Where(c => c.AgentId == agentId).OrderBy(c => c.NotBefore).ToListAsync(Ct);
    }

    [Fact]
    public async Task Welcome_CarriesThePublicUrl_AsTheConsoleAddress()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres, new Dictionary<string, string?>
        {
            ["BackupHub:PublicUrl"] = "https://backup.example.test:8443",
        });
        factory.StartKestrel();
        using var agent = await EnrolledTestAgent.EnrollAsync(factory);

        var (welcome, _) = await HelloAsync(agent, factory, agent.Certificate);

        welcome!.ConsoleUrl.Should().Be("https://backup.example.test:8443/", "the tray opens the UI, not the agents channel");
    }

    [Fact]
    public async Task Welcome_WithoutPublicUrl_CarriesNoConsoleAddress()
    {
        await using var factory = await StartAsync(postgres);
        using var agent = await EnrolledTestAgent.EnrollAsync(factory);

        var (welcome, _) = await HelloAsync(agent, factory, agent.Certificate);

        welcome!.ConsoleUrl.Should().BeEmpty();
    }

    [Fact]
    public async Task Welcome_CarriesTheRenewalWindow()
    {
        await using var factory = await StartAsync(postgres);
        using var agent = await EnrolledTestAgent.EnrollAsync(factory);

        var (welcome, _) = await HelloAsync(agent, factory, agent.Certificate);

        welcome!.CertificateRenewalWindowSeconds.Should().Be(30 * 60);
    }

    [Fact]
    public async Task Renew_WithinTheWindow_IssuesACertificateForTheNewKey()
    {
        await using var factory = await StartAsync(postgres);
        using var agent = await EnrolledTestAgent.EnrollAsync(factory);
        MakeEveryCertificateDue(factory);

        using var renewed = await RenewAsync(agent, factory);

        renewed.GetNameInfo(X509NameType.SimpleName, false).Should().Be(agent.AgentId.ToString());
        renewed.PublicKey.ExportSubjectPublicKeyInfo().Should().NotEqual(agent.Certificate.PublicKey.ExportSubjectPublicKeyInfo());
        renewed.Extensions.OfType<X509EnhancedKeyUsageExtension>().Single().EnhancedKeyUsages.Cast<Oid>()
            .Select(o => o.Value).Should().Equal(ClientAuthenticationOid);
        renewed.Issuer.Should().Be(agent.Certificate.Issuer);
        renewed.NotAfter.ToUniversalTime().Should().BeCloseTo(DateTime.UtcNow.AddHours(1), TimeSpan.FromMinutes(1));
        renewed.SerialNumber.Should().NotBe(agent.Certificate.SerialNumber);

        var certificates = await CertificatesAsync(factory, agent.AgentId);
        certificates.Should().HaveCount(2).And.OnlyContain(c => c.RevokedAt == null, "the old certificate is kept until the new one is used");
        await using var scope = TestTenants.Scope(factory);
        var audit = await scope.ServiceProvider.GetRequiredService<BackupHubDbContext>().AuditEntries.AsNoTracking()
            .SingleAsync(e => e.Action == AuditAction.AgentCertificateRenewed, Ct);
        audit.AgentId.Should().Be(agent.AgentId);
        audit.TenantId.Should().Be(Domain.Tenants.Tenant.DefaultId);
        audit.GetDetails().Should().Contain("serialNumber", renewed.SerialNumber);
    }

    [Fact]
    public async Task UsingTheNewCertificate_RevokesThePreviousOne()
    {
        await using var factory = await StartAsync(postgres);
        using var agent = await EnrolledTestAgent.EnrollAsync(factory);
        MakeEveryCertificateDue(factory);
        using var renewed = await RenewAsync(agent, factory);

        (await HelloAsync(agent, factory, renewed)).Welcome.Should().NotBeNull();
        (await HelloAsync(agent, factory, agent.Certificate)).Refusal.Should().Be(StatusCode.Unauthenticated);
        (await HelloAsync(agent, factory, renewed)).Welcome.Should().NotBeNull();

        var certificates = await CertificatesAsync(factory, agent.AgentId);
        certificates.Single(c => c.SerialNumber == agent.Certificate.SerialNumber).RevokedAt.Should().NotBeNull();
        certificates.Single(c => c.SerialNumber == renewed.SerialNumber).RevokedAt.Should().BeNull();
    }

    [Fact]
    public async Task UsingThePreviousCertificate_DropsTheUnusedSuccessor()
    {
        await using var factory = await StartAsync(postgres);
        using var agent = await EnrolledTestAgent.EnrollAsync(factory);
        MakeEveryCertificateDue(factory);
        using var renewed = await RenewAsync(agent, factory);

        // The agent did not keep the new certificate (crash, full disk): it goes on with the previous one.
        (await HelloAsync(agent, factory, agent.Certificate)).Welcome.Should().NotBeNull();
        (await HelloAsync(agent, factory, renewed)).Refusal.Should().Be(StatusCode.Unauthenticated);
        (await CertificatesAsync(factory, agent.AgentId)).Count(c => c.RevokedAt == null).Should().Be(1);
    }

    [Fact]
    public async Task RenewingAgain_DropsTheUnusedSuccessor()
    {
        await using var factory = await StartAsync(postgres);
        using var agent = await EnrolledTestAgent.EnrollAsync(factory);
        MakeEveryCertificateDue(factory);

        using var lost = await RenewAsync(agent, factory);
        using var kept = await RenewAsync(agent, factory);

        (await HelloAsync(agent, factory, lost)).Refusal.Should().Be(StatusCode.Unauthenticated);
        (await HelloAsync(agent, factory, kept)).Welcome.Should().NotBeNull();
        (await CertificatesAsync(factory, agent.AgentId)).Count(c => c.RevokedAt == null).Should().Be(1);
    }

    [Fact]
    public async Task Renew_OutsideTheWindow_IsAFailedPrecondition()
    {
        await using var factory = await StartAsync(postgres);
        using var agent = await EnrolledTestAgent.EnrollAsync(factory);
        using var client = agent.Connect(factory);

        (await RenewRefusedAsync(client, TestCsr.Ecdsa())).StatusCode.Should().Be(StatusCode.FailedPrecondition);
        (await CertificatesAsync(factory, agent.AgentId)).Should().ContainSingle();
    }

    [Fact]
    public async Task Renew_ForTheSameKeyOrAnInvalidRequest_IsAnInvalidArgument()
    {
        await using var factory = await StartAsync(postgres);
        using var agent = await EnrolledTestAgent.EnrollAsync(factory);
        MakeEveryCertificateDue(factory);
        using var client = agent.Connect(factory);
        using var currentKey = agent.Certificate.GetECDsaPrivateKey()!;
        var sameKey = new CertificateRequest("CN=agent", currentKey, HashAlgorithmName.SHA256).CreateSigningRequest();

        (await RenewRefusedAsync(client, sameKey)).StatusCode.Should().Be(StatusCode.InvalidArgument);
        (await RenewRefusedAsync(client, TestCsr.Tampered())).StatusCode.Should().Be(StatusCode.InvalidArgument);
        (await RenewRefusedAsync(client, TestCsr.Rsa(2048))).StatusCode.Should().Be(StatusCode.InvalidArgument);
        (await CertificatesAsync(factory, agent.AgentId)).Should().ContainSingle();
    }

    [Fact]
    public async Task Renew_WithoutCertificateOrRevoked_IsUnauthenticated()
    {
        await using var factory = await StartAsync(postgres);
        using var agent = await EnrolledTestAgent.EnrollAsync(factory);
        MakeEveryCertificateDue(factory);

        using (var anonymous = AgentChannelClient.Create("127.0.0.1", factory.AgentsPort, agent.CaFingerprint))
        {
            (await RenewRefusedAsync(anonymous, TestCsr.Ecdsa())).StatusCode.Should().Be(StatusCode.Unauthenticated);
        }

        await using (var scope = TestTenants.Scope(factory))
        {
            await scope.ServiceProvider.GetRequiredService<BackupHubDbContext>().Agents.Where(a => a.Id == agent.AgentId)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.Status, AgentStatus.Revoked), Ct);
        }

        using var client = agent.Connect(factory);
        (await RenewRefusedAsync(client, TestCsr.Ecdsa())).StatusCode.Should().Be(StatusCode.Unauthenticated);
        (await CertificatesAsync(factory, agent.AgentId)).Should().ContainSingle();
    }

    [Fact]
    public async Task Renew_KeepsTheTenantOfTheAgent()
    {
        await using var factory = await StartAsync(postgres);
        var tenantId = await TestTenants.CreateAsync(factory, "second");
        using var agent = await EnrolledTestAgent.EnrollAsync(factory, tenantId);
        MakeEveryCertificateDue(factory);

        using var renewed = await RenewAsync(agent, factory);

        await using var scope = TestTenants.Scope(factory, tenantId);
        var stored = await scope.ServiceProvider.GetRequiredService<BackupHubDbContext>().AgentCertificates.AsNoTracking()
            .SingleAsync(c => c.SerialNumber == renewed.SerialNumber, Ct);
        stored.TenantId.Should().Be(tenantId);
        stored.AgentId.Should().Be(agent.AgentId);
        (await HelloAsync(agent, factory, renewed)).Welcome.Should().NotBeNull();
    }
}
