using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BackupHub.Contracts;
using BackupHub.Infrastructure.Tls;
using Microsoft.Extensions.Logging;

namespace BackupHub.Infrastructure.Pki;

/// <summary>
/// TLS certificate of the agents channel, issued by the internal CA with the configured IP addresses and DNS names
/// (SECURITY.md S3). It embeds the CA (see <see cref="AgentChannelTrust"/>): the agent checks its fingerprint against
/// the one given with the token before sending it, then pins the CA. Regenerated when it nears expiry, when the names change or when the CA does.
/// </summary>
public sealed partial class AgentChannelCertificateProvider(
    CertificateAuthoritySettings settings,
    InternalCertificateAuthority authority,
    TimeProvider timeProvider,
    ILogger<AgentChannelCertificateProvider> logger)
{
    public const string CertificateFileName = "server.crt";
    public const string KeyFileName = "server.key";

    internal static readonly TimeSpan Lifetime = TimeSpan.FromDays(730);
    internal static readonly TimeSpan RenewBefore = TimeSpan.FromDays(30);

    private readonly Lock _gate = new();
    private X509Certificate2? _certificate;

    /// <summary>The channel certificate with its private key.</summary>
    public X509Certificate2 GetCertificate()
    {
        lock (_gate)
        {
            return _certificate ??= LoadOrCreate();
        }
    }

    /// <summary>The CA certificate without its key, sent in the TLS chain.</summary>
    public X509Certificate2 GetCaCertificate() => X509CertificateLoader.LoadCertificate(authority.CertificateDer);

    private X509Certificate2 LoadOrCreate()
    {
        var certPath = Path.Combine(settings.ChannelDirectory, CertificateFileName);
        var keyPath = Path.Combine(settings.ChannelDirectory, KeyFileName);
        if (File.Exists(certPath) && File.Exists(keyPath))
        {
            X509Certificate2 existing;
            using (var existingKey = ProtectedKeyFile.Load(keyPath, settings.KeyProtection, out var state))
            {
                KeyFileLog.Report(logger, state, KeyFileName);
                existing = PrivateFiles.WithKey(certPath, existingKey);
            }

            var reason = ReasonToRenew(existing);
            if (reason is null)
            {
                return existing;
            }

            LogRenewing(logger, reason);
            existing.Dispose();
        }

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var created = authority.IssueServerCertificate(settings.ChannelSubjectAltNames, Lifetime, key);
        PrivateFiles.CreateDirectory(settings.ChannelDirectory);
        ProtectedKeyFile.Save(keyPath, key, settings.KeyProtection);
        File.WriteAllText(certPath, created.ExportCertificatePem());
        var names = string.Join(", ", settings.ChannelSubjectAltNames);
        LogGenerated(logger, names);
        return PrivateFiles.WithKey(certPath, key);
    }

    private string? ReasonToRenew(X509Certificate2 certificate)
    {
        if (certificate.NotAfter.ToUniversalTime() - timeProvider.GetUtcNow().UtcDateTime < RenewBefore)
        {
            return "certificate expires soon";
        }

        var embedded = certificate.Extensions[AgentChannelTrust.CaCertificateExtensionOid]?.RawData;
        if (embedded is null || !embedded.AsSpan().SequenceEqual(authority.CertificateDer) || !AgentChannelTrust.ChainsTo(certificate, authority.Certificate))
        {
            return "not issued by the current internal CA";
        }

        var expected = Normalized(settings.ChannelSubjectAltNames);
        var extension = certificate.Extensions.OfType<X509SubjectAlternativeNameExtension>().FirstOrDefault();
        var actual = extension is null
            ? []
            : Normalized(extension.EnumerateDnsNames().Concat(extension.EnumerateIPAddresses().Select(ip => ip.ToString())));
        return expected.SetEquals(actual) ? null : "configured subject alternative names changed";
    }

    private static HashSet<string> Normalized(IEnumerable<string> names) =>
        names.Select(name => IPAddress.TryParse(name, out var ip) ? ip.ToString() : name.ToUpperInvariant())
            .ToHashSet(StringComparer.Ordinal);

    [LoggerMessage(Level = LogLevel.Information, Message = "Issued the agents channel certificate for: {Names}")]
    private static partial void LogGenerated(ILogger logger, string names);

    [LoggerMessage(Level = LogLevel.Information, Message = "Replacing the agents channel certificate: {Reason}")]
    private static partial void LogRenewing(ILogger logger, string reason);
}
