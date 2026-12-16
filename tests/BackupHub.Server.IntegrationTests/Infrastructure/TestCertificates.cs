using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace BackupHub.Server.IntegrationTests.Infrastructure;

internal static class TestCertificates
{
    /// <summary>Writes an operator-style certificate (PEM certificate and key in separate files).</summary>
    public static (string CertPath, string KeyPath) WritePem(string dnsName)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={dnsName}", key, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(dnsName);
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(30));

        var folder = Directory.CreateTempSubdirectory("bh-cert-").FullName;
        var certPath = Path.Combine(folder, "tls.crt");
        var keyPath = Path.Combine(folder, "tls.key");
        File.WriteAllText(certPath, certificate.ExportCertificatePem());
        File.WriteAllText(keyPath, key.ExportPkcs8PrivateKeyPem());
        return (certPath, keyPath);
    }

    public const string DataProtectionPassword = "test-pfx-password";

    private static readonly Lazy<string> SharedDataProtection = new(() => WriteDataProtectionPfx("bh-dp-shared"));

    /// <summary>
    /// Key ring certificate every test server uses by default (S5), generated once per run: password
    /// <see cref="DataProtectionPassword"/>.
    /// </summary>
    public static string SharedDataProtectionPfx => SharedDataProtection.Value;

    /// <summary>Writes a PKCS#12 file with an RSA key, protected by <paramref name="password"/>.</summary>
    public static string WriteDataProtectionPfx(string subject, string password = DataProtectionPassword, int keySize = 2048, bool withPrivateKey = true)
    {
        using var key = RSA.Create(keySize);
        var request = new CertificateRequest($"CN={subject}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddYears(5));
        using var exported = withPrivateKey ? certificate : X509CertificateLoader.LoadCertificate(certificate.RawData);
        var path = Path.Combine(Directory.CreateTempSubdirectory("bh-dp-").FullName, "dataprotection.pfx");
        File.WriteAllBytes(path, exported.Export(X509ContentType.Pkcs12, password));
        return path;
    }
}
