using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BackupHub.Contracts;
using BackupHub.Contracts.V1;

namespace BackupHub.Agent.Enrollment;

/// <summary>A certificate the agent accepted from <c>Enroll</c>.</summary>
public sealed record EnrolledCertificate(Guid AgentId, byte[] CertificateDer, byte[] CaDer);

/// <summary>
/// Checks the answer of <c>Enroll</c> before anything is stored: the CA is the one whose fingerprint came with the
/// token, the certificate names the agent, holds the key the agent generated, is for client authentication and is
/// signed by that CA.
/// </summary>
public static class EnrollmentResponseValidator
{
    /// <exception cref="EnrollmentException">With <see cref="EnrollmentFailure.InvalidResponse"/>.</exception>
    public static EnrolledCertificate Validate(EnrollResponse response, ECDsa key, ReadOnlySpan<byte> caFingerprint)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(key);

        if (!Guid.TryParse(response.AgentId, out var agentId) || agentId == Guid.Empty)
        {
            throw Invalid("the agent identifier is missing.");
        }

        var caDer = response.CaCertificateDer.ToByteArray();
        var certificateDer = response.CertificateDer.ToByteArray();
        using var ca = Load(caDer, "CA");
        using var certificate = Load(certificateDer, "agent");

        if (!CryptographicOperations.FixedTimeEquals(ca.GetCertHash(HashAlgorithmName.SHA256), caFingerprint))
        {
            throw Invalid("the CA is not the one whose fingerprint was given.");
        }

        if (IssuedCertificateCheck.Problem(certificate, agentId, key, ca) is { } problem)
        {
            throw Invalid(problem);
        }

        return new EnrolledCertificate(agentId, certificateDer, caDer);
    }

    private static X509Certificate2 Load(byte[] der, string what)
    {
        try
        {
            return X509CertificateLoader.LoadCertificate(der);
        }
        catch (CryptographicException e)
        {
            throw Invalid($"the {what} certificate cannot be read.", e);
        }
    }

    private static EnrollmentException Invalid(string reason, Exception? inner = null) =>
        new(EnrollmentFailure.InvalidResponse, "The server answered with an unacceptable certificate: " + reason, inner);
}

/// <summary>Checks of a certificate the server issued to this agent, at enrolment and at each renewal.</summary>
public static class IssuedCertificateCheck
{
    private const string ClientAuthenticationOid = "1.3.6.1.5.5.7.3.2";

    /// <returns>Why the certificate is unacceptable, or null when it names the agent, holds its new key, is for client
    /// authentication and is signed by the pinned CA.</returns>
    public static string? Problem(X509Certificate2 certificate, Guid agentId, ECDsa key, X509Certificate2 ca)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(ca);
        if (!string.Equals(certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false), agentId.ToString("D"), StringComparison.OrdinalIgnoreCase))
        {
            return "the certificate does not name this agent.";
        }

        if (!certificate.PublicKey.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(key.ExportSubjectPublicKeyInfo()))
        {
            return "the certificate is not for the key of this agent.";
        }

        var usages = certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>().SingleOrDefault()?.EnhancedKeyUsages;
        if (usages is null || !usages.Cast<Oid>().Any(o => o.Value == ClientAuthenticationOid))
        {
            return "the certificate is not for client authentication.";
        }

        return AgentChannelTrust.ChainsTo(certificate, ca) ? null : "the certificate is not signed by the CA or is not valid now.";
    }
}
