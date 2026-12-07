using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging;

namespace BackupHub.Infrastructure.Tls;

/// <summary>
/// Provides the HTTPS certificate of the UI (ADR-0012, SECURITY.md S18): the operator's certificate when one
/// is configured, otherwise a self-signed certificate generated once and kept in the data folder so the
/// browser warning (and the fingerprint the operator checked) stays the same across restarts.
/// </summary>
public sealed partial class TlsCertificateProvider(TlsCertificateSettings settings, TimeProvider timeProvider, ILogger<TlsCertificateProvider> logger)
{
    public const string CertificateFileName = "server.crt";
    public const string KeyFileName = "server.key";

    /// <summary>A self-signed certificate this close to expiry is replaced at startup.</summary>
    internal static readonly TimeSpan RenewBefore = TimeSpan.FromDays(30);
    internal static readonly TimeSpan SelfSignedLifetime = TimeSpan.FromDays(825);

    private readonly Lock _gate = new();
    private X509Certificate2? _certificate;

    /// <summary><c>true</c> when the certificate was supplied by the operator (HSTS is only sent in that case).</summary>
    public bool IsProvided => settings.CertificatePath is not null;

    /// <summary>Loads (or generates) the certificate once and returns it with its private key.</summary>
    public X509Certificate2 GetCertificate()
    {
        lock (_gate)
        {
            if (_certificate is null)
            {
                _certificate = IsProvided ? LoadProvided() : LoadOrCreateSelfSigned();
                // Computed once at startup: the operator compares it with what the browser shows.
                var fingerprint = FormatFingerprint(_certificate);
                LogFingerprint(logger, IsProvided ? "provided" : "self-signed", fingerprint);
            }

            return _certificate;
        }
    }

    /// <summary>
    /// Loads the certificate without generating or logging anything: used by the container health probe to
    /// pin the certificate it expects. Returns <c>null</c> when no certificate exists yet.
    /// </summary>
    public X509Certificate2? TryLoadExisting()
    {
        if (IsProvided)
        {
            return LoadProvided();
        }

        var (certPath, keyPath) = SelfSignedPaths();
        return File.Exists(certPath) && File.Exists(keyPath) ? LoadPem(certPath, keyPath) : null;
    }

    /// <summary>SHA-256 fingerprint as shown by browsers (<c>AA:BB:...</c>).</summary>
    public static string FormatFingerprint(X509Certificate2 certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        return Convert.ToHexString(certificate.GetCertHash(HashAlgorithmName.SHA256))
            .Chunk(2)
            .Select(pair => new string(pair))
            .Aggregate((left, right) => $"{left}:{right}");
    }

    private X509Certificate2 LoadProvided()
    {
        var certPath = settings.CertificatePath!;
        if (!File.Exists(certPath))
        {
            throw new FileNotFoundException("The configured TLS certificate file does not exist.", certPath);
        }

        if (settings.KeyPath is not null && !File.Exists(settings.KeyPath))
        {
            throw new FileNotFoundException("The configured TLS key file does not exist.", settings.KeyPath);
        }

        var certificate = LoadPem(certPath, settings.KeyPath);
        if (!certificate.HasPrivateKey)
        {
            throw new InvalidOperationException("The configured TLS certificate has no private key.");
        }

        return certificate;
    }

    private X509Certificate2 LoadOrCreateSelfSigned()
    {
        var (certPath, keyPath) = SelfSignedPaths();
        if (File.Exists(certPath) && File.Exists(keyPath))
        {
            var existing = LoadPem(certPath, keyPath);
            var reason = ReasonToRenew(existing);
            if (reason is null)
            {
                return existing;
            }

            LogRenewing(logger, reason);
            existing.Dispose();
        }

        return CreateSelfSigned(certPath, keyPath);
    }

    private string? ReasonToRenew(X509Certificate2 certificate)
    {
        if (certificate.NotAfter.ToUniversalTime() - timeProvider.GetUtcNow().UtcDateTime < RenewBefore)
        {
            return "certificate expires soon";
        }

        var expected = NormalizedNames(settings.SubjectAltNames);
        var actual = NormalizedNames(ReadSubjectAltNames(certificate));
        return expected.SetEquals(actual) ? null : "configured subject alternative names changed";
    }

    private X509Certificate2 CreateSelfSigned(string certPath, string keyPath)
    {
        var names = settings.SubjectAltNames;
        if (names.Count == 0)
        {
            throw new InvalidOperationException("At least one subject alternative name is required.");
        }

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        // No product name in the subject (white label): the first configured name identifies the server.
        var subject = new X500DistinguishedName($"CN={EscapeCommonName(names.First())}");
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256);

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
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));

        var now = timeProvider.GetUtcNow();
        using var created = request.CreateSelfSigned(now.AddMinutes(-5), now.Add(SelfSignedLifetime));

        Directory.CreateDirectory(Path.GetDirectoryName(certPath)!);
        RestrictDirectory(Path.GetDirectoryName(certPath)!);
        WritePrivateFile(keyPath, key.ExportPkcs8PrivateKeyPem());
        File.WriteAllText(certPath, created.ExportCertificatePem());

        var nameList = string.Join(", ", names);
        LogGenerated(logger, nameList);
        return LoadPem(certPath, keyPath);
    }

    private (string CertPath, string KeyPath) SelfSignedPaths() =>
        (Path.Combine(settings.DataDirectory, CertificateFileName), Path.Combine(settings.DataDirectory, KeyFileName));

    private static X509Certificate2 LoadPem(string certPath, string? keyPath)
    {
        using var pem = X509Certificate2.CreateFromPemFile(certPath, keyPath);
        // Round-trip through PKCS#12: on Windows, SslStream cannot use the ephemeral key of a PEM-loaded certificate.
        return X509CertificateLoader.LoadPkcs12(pem.Export(X509ContentType.Pkcs12), null);
    }

    private static void WritePrivateFile(string path, string content)
    {
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using (var stream = new FileStream(path, options))
        using (var writer = new StreamWriter(stream))
        {
            writer.Write(content);
        }

        // UnixCreateMode only applies to new files: enforce 0600 when overwriting an existing key too.
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    private static void RestrictDirectory(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static IEnumerable<string> ReadSubjectAltNames(X509Certificate2 certificate)
    {
        var extension = certificate.Extensions.OfType<X509SubjectAlternativeNameExtension>().FirstOrDefault();
        if (extension is null)
        {
            return [];
        }

        return extension.EnumerateDnsNames().Concat(extension.EnumerateIPAddresses().Select(ip => ip.ToString()));
    }

    private static HashSet<string> NormalizedNames(IEnumerable<string> names) =>
        names.Select(name => IPAddress.TryParse(name, out var ip) ? ip.ToString() : name.ToUpperInvariant())
            .ToHashSet(StringComparer.Ordinal);

    private static string EscapeCommonName(string name) =>
        name.Replace("\\", "\\\\", StringComparison.Ordinal).Replace(",", "\\,", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal).Replace("=", "\\=", StringComparison.Ordinal);

    [LoggerMessage(Level = LogLevel.Information, Message = "TLS fingerprint ({Origin} certificate, SHA-256): {Fingerprint}")]
    private static partial void LogFingerprint(ILogger logger, string origin, string fingerprint);

    [LoggerMessage(Level = LogLevel.Information, Message = "Generated a self-signed TLS certificate for: {Names}")]
    private static partial void LogGenerated(ILogger logger, string names);

    [LoggerMessage(Level = LogLevel.Information, Message = "Replacing the self-signed TLS certificate: {Reason}")]
    private static partial void LogRenewing(ILogger logger, string reason);
}
