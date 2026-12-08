using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace BackupHub.Agent.Identity;

/// <summary>The enrolled agent: its identifier, its client certificate (with key) and the pinned CA.</summary>
public sealed class AgentIdentity(Guid agentId, X509Certificate2 certificate, X509Certificate2 ca) : IDisposable
{
    public Guid AgentId { get; } = agentId;

    public X509Certificate2 Certificate { get; } = certificate;

    public X509Certificate2 Ca { get; } = ca;

    public void Dispose()
    {
        Certificate.Dispose();
        Ca.Dispose();
    }
}

/// <summary>
/// Stores the agent identity in <c>&lt;dataDirectory&gt;/identity</c>: <c>agent.key</c> (protected, see
/// <see cref="PrivateKeyProtection"/>), <c>ca.crt</c>, then <c>agent.crt</c>, written last: its presence marks a
/// complete enrolment. Leftovers of an interrupted enrolment are overwritten by the next one.
/// A renewal writes <c>agent.next.key</c> then <c>agent.next.crt</c>, then renames them over the current pair; a
/// renewal interrupted at any point is completed or dropped by the next <see cref="Load"/>.
/// </summary>
public sealed class AgentIdentityStore(string dataDirectory)
{
    public const string DirectoryName = "identity";
    public const string KeyFileName = "agent.key";
    public const string CertificateFileName = "agent.crt";
    public const string CaFileName = "ca.crt";
    public const string NextKeyFileName = "agent.next.key";
    public const string NextCertificateFileName = "agent.next.crt";

    public string IdentityDirectory { get; } = Path.Combine(dataDirectory, DirectoryName);

    private string KeyPath => Path.Combine(IdentityDirectory, KeyFileName);

    private string CertificatePath => Path.Combine(IdentityDirectory, CertificateFileName);

    private string CaPath => Path.Combine(IdentityDirectory, CaFileName);

    private string NextKeyPath => Path.Combine(IdentityDirectory, NextKeyFileName);

    private string NextCertificatePath => Path.Combine(IdentityDirectory, NextCertificateFileName);

    public bool IsEnrolled => File.Exists(CertificatePath);

    public void Save(ECDsa key, ReadOnlySpan<byte> certificateDer, ReadOnlySpan<byte> caDer)
    {
        ArgumentNullException.ThrowIfNull(key);
        SecureFiles.CreateDirectory(IdentityDirectory);
        SecureFiles.WriteAtomically(KeyPath, PrivateKeyProtection.Protect(key));
        SecureFiles.WriteAtomically(CaPath, System.Text.Encoding.ASCII.GetBytes(PemEncoding.WriteString("CERTIFICATE", caDer)));
        SecureFiles.WriteAtomically(CertificatePath, System.Text.Encoding.ASCII.GetBytes(PemEncoding.WriteString("CERTIFICATE", certificateDer)));
    }

    /// <summary>
    /// Replaces the key and certificate after a renewal (the CA stays the one pinned at enrolment). The new pair is
    /// complete on disk before the current one is replaced.
    /// </summary>
    public void SaveRenewed(ECDsa key, ReadOnlySpan<byte> certificateDer)
    {
        ArgumentNullException.ThrowIfNull(key);
        SecureFiles.WriteAtomically(NextKeyPath, PrivateKeyProtection.Protect(key));
        SecureFiles.WriteAtomically(NextCertificatePath, System.Text.Encoding.ASCII.GetBytes(PemEncoding.WriteString("CERTIFICATE", certificateDer)));
        CompletePendingRenewal();
    }

    /// <summary>The stored identity, or null when the agent is not enrolled.</summary>
    /// <exception cref="InvalidOperationException">The identity is incomplete or inconsistent.</exception>
    public AgentIdentity? Load()
    {
        if (!IsEnrolled)
        {
            return null;
        }

        CompletePendingRenewal();

        if (!File.Exists(KeyPath) || !File.Exists(CaPath))
        {
            throw new InvalidOperationException($"The agent identity in {IdentityDirectory} is incomplete: enrol the agent again.");
        }

        using var publicCertificate = X509Certificate2.CreateFromPem(File.ReadAllText(CertificatePath));
        var ca = X509Certificate2.CreateFromPem(File.ReadAllText(CaPath));
        try
        {
            if (!Guid.TryParse(publicCertificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false), out var agentId))
            {
                throw new InvalidOperationException("The agent certificate does not name an agent.");
            }

            using var key = PrivateKeyProtection.Unprotect(File.ReadAllBytes(KeyPath));
            if (!publicCertificate.PublicKey.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(key.ExportSubjectPublicKeyInfo()))
            {
                throw new InvalidOperationException("The agent certificate does not match its private key.");
            }

            using var withKey = publicCertificate.CopyWithPrivateKey(key);
            // Round trip through PKCS#12: SChannel (Windows) cannot use an ephemeral key for client authentication.
            var certificate = X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null);
            return new AgentIdentity(agentId, certificate, ca);
        }
        catch
        {
            ca.Dispose();
            throw;
        }
    }

    /// <summary>
    /// <c>agent.next.crt</c> is written last: when present, the renewed pair is complete and is moved over the current
    /// one, key first. Its key is <c>agent.next.key</c>, or <c>agent.key</c> when an interrupted promotion already
    /// moved it. A pair that does not match is dropped: the agent keeps its current certificate and renews again.
    /// </summary>
    private void CompletePendingRenewal()
    {
        if (!File.Exists(NextCertificatePath))
        {
            File.Delete(NextKeyPath);
            return;
        }

        var keyPath = File.Exists(NextKeyPath) ? NextKeyPath : KeyPath;
        if (!PairMatches(NextCertificatePath, keyPath))
        {
            File.Delete(NextKeyPath);
            File.Delete(NextCertificatePath);
            return;
        }

        if (keyPath == NextKeyPath)
        {
            File.Move(NextKeyPath, KeyPath, overwrite: true);
        }

        File.Move(NextCertificatePath, CertificatePath, overwrite: true);
    }

    private static bool PairMatches(string certificatePath, string keyPath)
    {
        try
        {
            using var certificate = X509Certificate2.CreateFromPem(File.ReadAllText(certificatePath));
            using var key = PrivateKeyProtection.Unprotect(File.ReadAllBytes(keyPath));
            return certificate.PublicKey.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(key.ExportSubjectPublicKeyInfo());
        }
        catch (Exception e) when (e is CryptographicException or IOException or ArgumentException)
        {
            return false;
        }
    }
}
