using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace BackupHub.Spike.Server;

/// <summary>
/// In-memory certificate authority used by the spike. Generates a root CA, a server
/// certificate and client certificates with <see cref="CertificateRequest"/>.
/// </summary>
/// <remarks>
/// Certificates built from ephemeral keys cannot be used by SChannel on Windows for TLS.
/// Every certificate with a private key is therefore round-tripped through PKCS#12
/// before being returned, which makes the same code work on Linux, Windows and macOS.
/// </remarks>
public sealed class TestCertificateAuthority : IDisposable
{
    private static readonly Oid ServerAuthOid = new("1.3.6.1.5.5.7.3.1");
    private static readonly Oid ClientAuthOid = new("1.3.6.1.5.5.7.3.2");

    private TestCertificateAuthority(X509Certificate2 root) => RootCertificate = root;

    /// <summary>Root CA certificate, with its private key.</summary>
    public X509Certificate2 RootCertificate { get; }

    public static TestCertificateAuthority Create(string commonName = "BackupHub Spike Root CA")
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={commonName}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));

        var now = DateTimeOffset.UtcNow;
        using var root = request.CreateSelfSigned(now.AddDays(-30), now.AddYears(10));
        return new TestCertificateAuthority(Persist(root));
    }

    /// <summary>Issues a TLS server certificate valid for localhost and the loopback addresses.</summary>
    public X509Certificate2 IssueServerCertificate(string dnsName = "localhost")
    {
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(dnsName);
        san.AddIpAddress(IPAddress.Loopback);
        san.AddIpAddress(IPAddress.IPv6Loopback);
        return Issue($"CN={dnsName}", ServerAuthOid, san.Build(), DateTimeOffset.UtcNow.AddDays(30));
    }

    /// <summary>Issues a client authentication certificate (one per agent in the real product).</summary>
    public X509Certificate2 IssueClientCertificate(string commonName, DateTimeOffset? notAfter = null)
        => Issue($"CN={commonName}", ClientAuthOid, null, notAfter ?? DateTimeOffset.UtcNow.AddDays(30));

    private X509Certificate2 Issue(string subject, Oid usage, X509Extension? san, DateTimeOffset notAfter)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([usage], false));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(RootCertificate, true, false));
        if (san is not null)
        {
            request.CertificateExtensions.Add(san);
        }

        var serial = RandomNumberGenerator.GetBytes(16);
        serial[0] &= 0x7F; // keep the serial number positive
        var notBefore = DateTimeOffset.UtcNow.AddMinutes(-5);
        if (notAfter <= notBefore)
        {
            notBefore = notAfter.AddDays(-1);
        }

        using var publicOnly = request.Create(RootCertificate, notBefore, notAfter, serial);
        using var withKey = publicOnly.CopyWithPrivateKey(key);
        return Persist(withKey);
    }

    /// <summary>
    /// Validates that <paramref name="certificate"/> chains to this CA only (system roots are ignored).
    /// </summary>
    public bool Validates(X509Certificate2 certificate) => ValidateChain(certificate, RootCertificate);

    /// <summary>Chain validation against a single pinned root, ignoring the OS trust store.</summary>
    public static bool ValidateChain(X509Certificate2 certificate, X509Certificate2 root)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        ArgumentNullException.ThrowIfNull(root);

        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(root);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
        return chain.Build(certificate);
    }

    private static X509Certificate2 Persist(X509Certificate2 certificate)
    {
        var flags = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? X509KeyStorageFlags.Exportable
            : X509KeyStorageFlags.Exportable | X509KeyStorageFlags.EphemeralKeySet;
        return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pkcs12), password: null, flags);
    }

    public void Dispose() => RootCertificate.Dispose();
}
