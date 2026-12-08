using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BackupHub.Contracts.V1;
using Google.Protobuf;

namespace BackupHub.Agent.Tests;

/// <summary>A small CA issuing agent certificates the way the server does (02a-1).</summary>
public sealed class TestPki : IDisposable
{
    public TestPki()
    {
        CaKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=Test Agent CA", CaKey, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        Ca = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
    }

    public ECDsa CaKey { get; }

    public X509Certificate2 Ca { get; }

    public byte[] Fingerprint => Ca.GetCertHash(HashAlgorithmName.SHA256);

    public byte[] Issue(ECDsa agentKey, Guid agentId, string? eku = "1.3.6.1.5.5.7.3.2", ECDsa? signer = null)
    {
        var request = new CertificateRequest($"CN={agentId:D}", agentKey, HashAlgorithmName.SHA256);
        if (eku is not null)
        {
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(eku)], false));
        }

        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(Ca, true, false));
        var serial = RandomNumberGenerator.GetBytes(16);
        serial[0] &= 0x7F;
        using var certificate = request.Create(
            Ca.SubjectName, X509SignatureGenerator.CreateForECDsa(signer ?? CaKey), DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(90), serial);
        return certificate.RawData;
    }

    public EnrollResponse Response(ECDsa agentKey, Guid agentId) => new()
    {
        AgentId = agentId.ToString(),
        CertificateDer = ByteString.CopyFrom(Issue(agentKey, agentId)),
        CaCertificateDer = ByteString.CopyFrom(Ca.RawData),
    };

    public void Dispose()
    {
        Ca.Dispose();
        CaKey.Dispose();
    }
}
