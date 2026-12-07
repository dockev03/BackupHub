using BackupHub.Spike.Server;

namespace Spike.Tests;

public sealed class CertificateAuthorityTests
{
    [Fact]
    public void IssuedClientCertificate_ChainsToItsCa_Only()
    {
        using var ca = TestCertificateAuthority.Create();
        using var other = TestCertificateAuthority.Create("Other CA");
        using var cert = ca.IssueClientCertificate("agent-x");

        cert.HasPrivateKey.Should().BeTrue();
        ca.Validates(cert).Should().BeTrue();
        other.Validates(cert).Should().BeFalse();
    }
}
