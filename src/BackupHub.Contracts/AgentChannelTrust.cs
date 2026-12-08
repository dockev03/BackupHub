using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace BackupHub.Contracts;

/// <summary>
/// How an agent trusts the agents channel without trusting anything blindly (SECURITY.md S3). The server's TLS
/// certificate carries the internal CA certificate in a private, non-critical extension (TLS stacks drop a
/// self-signed root from the chain they send). Before sending its token, the agent takes the CA from that extension,
/// compares its SHA-256 with the fingerprint given with the token, and checks the server certificate is signed by it.
/// After enrolment, the agent pins the CA returned by <c>Enroll</c> and only checks the chain.
/// </summary>
public static class AgentChannelTrust
{
    /// <summary>
    /// Private OID of the extension holding the CA certificate (DER), derived from a GUID under the arc Microsoft
    /// documents for unregistered private OIDs. Not the UUID arc 2.25: Windows cannot read its 128-bit arc.
    /// </summary>
    public const string CaCertificateExtensionOid = "1.2.840.113556.1.8000.2554.5940.327.48164.16833.46061.6962874.6474770";

    /// <summary>Parses a SHA-256 fingerprint written as hex, with or without colons (as the UI shows it).</summary>
    /// <exception cref="FormatException">Not 32 bytes of hex.</exception>
    public static byte[] ParseFingerprint(string fingerprint)
    {
        ArgumentNullException.ThrowIfNull(fingerprint);
        var hex = fingerprint.Replace(":", string.Empty, StringComparison.Ordinal).Trim();
        if (hex.Length != 64 || !hex.All(char.IsAsciiHexDigit))
        {
            throw new FormatException("A CA fingerprint is 32 bytes of hexadecimal (SHA-256).");
        }

        return Convert.FromHexString(hex);
    }

    /// <summary>Formats a SHA-256 fingerprint as upper-case hex pairs separated by colons.</summary>
    public static string FormatFingerprint(ReadOnlySpan<byte> sha256) =>
        string.Join(':', sha256.ToArray().Select(b => b.ToString("X2", CultureInfo.InvariantCulture)));

    /// <summary>
    /// The CA embedded in the server certificate, when its SHA-256 is <paramref name="expectedFingerprint"/> and it
    /// signed <paramref name="serverCertificate"/>; otherwise null. The caller disposes the returned certificate.
    /// </summary>
    public static X509Certificate2? FindPinnedCa(X509Certificate2 serverCertificate, ReadOnlySpan<byte> expectedFingerprint)
    {
        ArgumentNullException.ThrowIfNull(serverCertificate);
        var extension = serverCertificate.Extensions[CaCertificateExtensionOid];
        if (extension is null)
        {
            return null;
        }

        X509Certificate2 ca;
        try
        {
            ca = X509CertificateLoader.LoadCertificate(extension.RawData);
        }
        catch (CryptographicException)
        {
            return null;
        }

        if (!CryptographicOperations.FixedTimeEquals(ca.GetCertHash(HashAlgorithmName.SHA256), expectedFingerprint) || !ChainsTo(serverCertificate, ca))
        {
            ca.Dispose();
            return null;
        }

        return ca;
    }

    /// <summary>True when <paramref name="certificate"/> is valid now and chains to <paramref name="ca"/>, and to it only.</summary>
    public static bool ChainsTo(X509Certificate2 certificate, X509Certificate2 ca)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        ArgumentNullException.ThrowIfNull(ca);
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(ca);
        // Revocation of the server certificate is not used: the agent trusts a single, pinned CA.
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        return chain.Build(certificate);
    }
}
