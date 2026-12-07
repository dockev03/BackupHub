using BackupHub.Spike;
using BackupHub.Spike.Client;
using Grpc.Core;

namespace Spike.Tests;

public sealed class MutualTlsTests(SpikeFixture fixture) : IClassFixture<SpikeFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task PublicPing_WithoutClientCertificate_IsAccepted()
    {
        using var channel = SpikeChannelFactory.Create(fixture.Address, fixture.Ca.RootCertificate, clientCertificate: null);
        var client = new SpikeGateway.SpikeGatewayClient(channel);

        var reply = await client.PublicPingAsync(new PingRequest { Nonce = "n1" }, cancellationToken: Ct);

        reply.Nonce.Should().Be("n1");
        reply.ClientIdentity.Should().BeEmpty();
    }

    [Fact]
    public async Task SecurePing_WithoutClientCertificate_IsRejected()
    {
        using var channel = SpikeChannelFactory.Create(fixture.Address, fixture.Ca.RootCertificate, clientCertificate: null);
        var client = new SpikeGateway.SpikeGatewayClient(channel);

        var act = async () => await client.SecurePingAsync(new PingRequest { Nonce = "n2" }, cancellationToken: Ct);

        (await act.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.Unauthenticated);
    }

    [Fact]
    public async Task SecurePing_WithCertificateFromAnotherCa_IsRejected()
    {
        using var rogue = fixture.RogueCa.IssueClientCertificate("agent-rogue");
        using var channel = SpikeChannelFactory.Create(fixture.Address, fixture.Ca.RootCertificate, rogue);
        var client = new SpikeGateway.SpikeGatewayClient(channel);

        var act = async () => await client.SecurePingAsync(new PingRequest { Nonce = "n3" }, cancellationToken: Ct);

        (await act.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.Unauthenticated);
    }

    [Fact]
    public async Task SecurePing_WithSelfSignedCertificateReusingTheCaName_IsRejected()
    {
        // An attacker can copy the CA subject name; only the signature chain matters.
        using var impostorCa = BackupHub.Spike.Server.TestCertificateAuthority.Create(fixture.Ca.RootCertificate.GetNameInfo(System.Security.Cryptography.X509Certificates.X509NameType.SimpleName, false));
        using var impostor = impostorCa.IssueClientCertificate("agent-impostor");
        using var channel = SpikeChannelFactory.Create(fixture.Address, fixture.Ca.RootCertificate, impostor);
        var client = new SpikeGateway.SpikeGatewayClient(channel);

        var act = async () => await client.SecurePingAsync(new PingRequest { Nonce = "n4" }, cancellationToken: Ct);

        (await act.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.Unauthenticated);
    }

    [Fact]
    public async Task SecurePing_WithExpiredCertificateFromTheCa_IsRejected()
    {
        using var expired = fixture.Ca.IssueClientCertificate("agent-expired", DateTimeOffset.UtcNow.AddDays(-1));
        using var channel = SpikeChannelFactory.Create(fixture.Address, fixture.Ca.RootCertificate, expired);
        var client = new SpikeGateway.SpikeGatewayClient(channel);

        var act = async () => await client.SecurePingAsync(new PingRequest { Nonce = "n5" }, cancellationToken: Ct);

        (await act.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.Unauthenticated);
    }

    [Fact]
    public async Task SecurePing_WithValidCertificate_IsAcceptedAndIdentified()
    {
        using var cert = fixture.Ca.IssueClientCertificate("agent-01");
        using var channel = SpikeChannelFactory.Create(fixture.Address, fixture.Ca.RootCertificate, cert);
        var client = new SpikeGateway.SpikeGatewayClient(channel);

        var reply = await client.SecurePingAsync(new PingRequest { Nonce = "n6" }, cancellationToken: Ct);

        reply.Nonce.Should().Be("n6");
        reply.ClientIdentity.Should().Be("agent-01");
    }

    [Fact]
    public async Task Client_RejectsServerCertificateNotIssuedByThePinnedCa()
    {
        // The client pins the internal CA: a server presenting another chain is refused.
        using var channel = SpikeChannelFactory.Create(fixture.Address, fixture.RogueCa.RootCertificate, clientCertificate: null);
        var client = new SpikeGateway.SpikeGatewayClient(channel);

        var act = async () => await client.PublicPingAsync(new PingRequest { Nonce = "n7" }, cancellationToken: Ct);

        // TLS handshake failure surfaces as Unavailable or Internal depending on the platform.
        (await act.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().BeOneOf(StatusCode.Unavailable, StatusCode.Internal);
    }

    [Fact]
    public async Task Connect_WithoutClientCertificate_IsRejectedAndNotRetried()
    {
        using var channel = SpikeChannelFactory.Create(fixture.Address, fixture.Ca.RootCertificate, clientCertificate: null);
        var connection = new ResilientAgentConnection(channel);

        var act = async () => await connection.RunAsync(Ct);

        (await act.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.Unauthenticated);
        connection.TransportFailures.Should().Be(0);
    }
}
