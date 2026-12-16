using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BackupHub.Application.Agents;
using BackupHub.Contracts;
using BackupHub.Infrastructure.Agents;
using BackupHub.Infrastructure.Tls;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BackupHub.Infrastructure.Pki;

/// <summary>
/// The internal CA of the agents channel (SECURITY.md S3): ECDSA P-256, valid 10 years, generated at the first
/// start in <c>data/ca</c> (0600), never in the database. Its key is encrypted with the key ring certificate, kept
/// outside the data volume (<see cref="ProtectedKeyFile"/>); a key found in clear is encrypted at startup. It signs the agents' client certificates and the server
/// certificate of the agents channel.
/// </summary>
public sealed partial class InternalCertificateAuthority(
    CertificateAuthoritySettings settings,
    IOptions<AgentsOptions> options,
    TimeProvider timeProvider,
    ILogger<InternalCertificateAuthority> logger) : ICertificateAuthority, IDisposable
{
    public const string CertificateFileName = "ca.crt";
    public const string KeyFileName = "ca.key";

    /// <summary>A PKCS#10 request is a few hundred bytes; anything far larger is refused before parsing.</summary>
    public const int MaxCsrLength = 16 * 1024;

    internal static readonly TimeSpan Lifetime = TimeSpan.FromDays(3650);

    /// <summary>Certificates start slightly in the past: the agent's clock may be a little late.</summary>
    internal static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(5);

    private const string EcPublicKeyOid = "1.2.840.10045.2.1";
    private const string RsaPublicKeyOid = "1.2.840.113549.1.1.1";
    private const string ClientAuthOid = "1.3.6.1.5.5.7.3.2";
    private const string ServerAuthOid = "1.3.6.1.5.5.7.3.1";
    private const int MinRsaKeySize = 3072;

    private static readonly HashSet<string> AllowedCurves = new(StringComparer.OrdinalIgnoreCase)
    {
        "1.2.840.10045.3.1.7", "nistP256", "ECDSA_P256", "secp256r1",
        "1.3.132.0.34", "nistP384", "ECDSA_P384", "secp384r1",
    };

    private readonly Lock _gate = new();
    private X509Certificate2? _certificate;

    /// <summary>The CA certificate with its private key.</summary>
    public X509Certificate2 Certificate
    {
        get
        {
            lock (_gate)
            {
                if (_certificate is null)
                {
                    _certificate = LoadOrCreate();
                    var fingerprint = TlsCertificateProvider.FormatFingerprint(_certificate);
                    LogFingerprint(logger, fingerprint);
                }

                return _certificate;
            }
        }
    }

    public string Fingerprint => TlsCertificateProvider.FormatFingerprint(Certificate);

    public byte[] CertificateDer => Certificate.RawData;

    public IssuedCertificate IssueAgentCertificate(ReadOnlyMemory<byte> csrDer, Guid agentId)
    {
        var request = LoadRequest(csrDer.Span);
        var isRsa = request.PublicKey.Oid.Value == RsaPublicKeyOid;

        var issued = new CertificateRequest(new X500DistinguishedName($"CN={agentId:D}"), request.PublicKey, HashAlgorithmName.SHA256);
        issued.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        issued.CertificateExtensions.Add(new X509KeyUsageExtension(
            isRsa ? X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment : X509KeyUsageFlags.DigitalSignature,
            true));
        issued.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(ClientAuthOid)], false));

        using var certificate = Sign(issued, options.Value.CertificateLifetime);
        return new IssuedCertificate(
            certificate.RawData,
            certificate.GetCertHashString(HashAlgorithmName.SHA256),
            certificate.SerialNumber,
            new DateTimeOffset(certificate.NotBefore.ToUniversalTime()),
            new DateTimeOffset(certificate.NotAfter.ToUniversalTime()));
    }

    /// <summary>
    /// Issues the TLS certificate of the agents channel for <paramref name="key"/> (public part only: the caller keeps
    /// and stores the key, which stays exportable that way on every platform).
    /// </summary>
    internal X509Certificate2 IssueServerCertificate(IReadOnlyCollection<string> names, TimeSpan lifetime, ECDsa key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (names.Count == 0)
        {
            throw new InvalidOperationException("At least one subject alternative name is required.");
        }

        var request = new CertificateRequest(new X500DistinguishedName($"CN={EscapeCommonName(names.First())}"), key, HashAlgorithmName.SHA256);
        var sanBuilder = new SubjectAlternativeNameBuilder();
        foreach (var name in names)
        {
            if (IPAddress.TryParse(name, out var address))
            {
                sanBuilder.AddIpAddress(address);
            }
            else
            {
                sanBuilder.AddDnsName(name);
            }
        }

        request.CertificateExtensions.Add(sanBuilder.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(ServerAuthOid)], false));
        // The CA itself, for the agent's fingerprint check before enrolment (AgentChannelTrust).
        request.CertificateExtensions.Add(new X509Extension(new Oid(AgentChannelTrust.CaCertificateExtensionOid), Certificate.RawData, false));

        return Sign(request, lifetime);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _certificate?.Dispose();
            _certificate = null;
        }
    }

    private static CertificateRequest LoadRequest(ReadOnlySpan<byte> csrDer)
    {
        if (csrDer.IsEmpty || csrDer.Length > MaxCsrLength)
        {
            throw new InvalidCertificateRequestException("The certificate request is empty or too large.");
        }

        CertificateRequest request;
        try
        {
            // Default options check the request's own signature: the agent proves it holds the private key.
            request = CertificateRequest.LoadSigningRequest(csrDer, HashAlgorithmName.SHA256, out var consumed, CertificateRequestLoadOptions.Default);
            if (consumed != csrDer.Length)
            {
                throw new InvalidCertificateRequestException("The certificate request has trailing data.");
            }
        }
        catch (CryptographicException)
        {
            throw new InvalidCertificateRequestException("The certificate request is malformed or its signature is invalid.");
        }

        if (!IsAcceptedKey(request.PublicKey))
        {
            throw new InvalidCertificateRequestException("The key of the certificate request is not accepted (ECDSA P-256/P-384 or RSA 3072+).");
        }

        return request;
    }

    private static bool IsAcceptedKey(PublicKey publicKey)
    {
        try
        {
            switch (publicKey.Oid.Value)
            {
                case EcPublicKeyOid:
                    using (var ec = publicKey.GetECDsaPublicKey())
                    {
                        var curve = ec?.ExportParameters(false).Curve.Oid;
                        return curve is not null
                            && ((curve.Value is not null && AllowedCurves.Contains(curve.Value))
                                || (curve.FriendlyName is not null && AllowedCurves.Contains(curve.FriendlyName)));
                    }

                case RsaPublicKeyOid:
                    using (var rsa = publicKey.GetRSAPublicKey())
                    {
                        return rsa is not null && rsa.KeySize >= MinRsaKeySize;
                    }

                default:
                    return false;
            }
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private X509Certificate2 Sign(CertificateRequest request, TimeSpan lifetime)
    {
        var ca = Certificate;
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(ca, true, false));

        var now = timeProvider.GetUtcNow();
        var notBefore = now - ClockSkew;
        var caNotAfter = new DateTimeOffset(ca.NotAfter.ToUniversalTime());
        var notAfter = now + lifetime < caNotAfter ? now + lifetime : caNotAfter;
        // Explicit generator: an RSA agent key is signed by the ECDSA CA key (the plain overload refuses mixed algorithms).
        using var caKey = ca.GetECDsaPrivateKey() ?? throw new InvalidOperationException("The internal CA has no ECDSA private key.");
        return request.Create(ca.SubjectName, X509SignatureGenerator.CreateForECDsa(caKey), notBefore, notAfter, NewSerialNumber());
    }

    private static byte[] NewSerialNumber()
    {
        var serial = RandomNumberGenerator.GetBytes(16);
        // Positive (top bit clear) and without a leading zero byte, as RFC 5280 expects.
        serial[0] = (byte)((serial[0] & 0x7F) | 0x40);
        return serial;
    }

    private X509Certificate2 LoadOrCreate()
    {
        var certPath = Path.Combine(settings.CaDirectory, CertificateFileName);
        var keyPath = Path.Combine(settings.CaDirectory, KeyFileName);
        var hasCert = File.Exists(certPath);
        var hasKey = File.Exists(keyPath);
        if (hasCert && hasKey)
        {
            using var existing = ProtectedKeyFile.Load(keyPath, settings.KeyProtection, out var state);
            KeyFileLog.Report(logger, state, KeyFileName);
            return PrivateFiles.WithKey(certPath, existing);
        }

        if (hasCert || hasKey)
        {
            // Never replace half a CA silently: every enrolled agent would have to enrol again.
            throw new InvalidOperationException($"The internal CA in '{settings.CaDirectory}' is incomplete: restore both {CertificateFileName} and {KeyFileName}.");
        }

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        // No product name (white label); a random suffix tells two installations apart.
        var subject = new X500DistinguishedName($"CN=Agent CA {Convert.ToHexString(RandomNumberGenerator.GetBytes(4))}");
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));

        var now = timeProvider.GetUtcNow();
        using var created = request.CreateSelfSigned(now - ClockSkew, now + Lifetime);

        PrivateFiles.CreateDirectory(settings.CaDirectory);
        // The key first: a crash before the certificate is written leaves an incomplete CA, refused at the next start.
        ProtectedKeyFile.Save(keyPath, key, settings.KeyProtection);
        File.WriteAllText(certPath, created.ExportCertificatePem());
        LogGenerated(logger);
        KeyFileLog.Report(logger, settings.KeyProtection is null ? KeyFileState.Unprotected : KeyFileState.Protected, KeyFileName);
        return PrivateFiles.WithKey(certPath, key);
    }

    private static string EscapeCommonName(string name) =>
        name.Replace("\\", "\\\\", StringComparison.Ordinal).Replace(",", "\\,", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal).Replace("=", "\\=", StringComparison.Ordinal);

    [LoggerMessage(Level = LogLevel.Information, Message = "Agents CA fingerprint (SHA-256): {Fingerprint}")]
    private static partial void LogFingerprint(ILogger logger, string fingerprint);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Generated a new internal CA for the agents channel")]
    private static partial void LogGenerated(ILogger logger);
}
