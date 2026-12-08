using System.Security.Cryptography;
using BackupHub.Domain.Agents;

namespace BackupHub.Application.Agents;

/// <summary>
/// The internal CA of the agents channel (SECURITY.md S3): its key never leaves the server's data folder, its
/// SHA-256 fingerprint is given to the agent with the enrollment token so the agent trusts nothing blindly.
/// </summary>
public interface ICertificateAuthority
{
    /// <summary>SHA-256 of the CA certificate, upper-case hex pairs separated by colons.</summary>
    string Fingerprint { get; }

    byte[] CertificateDer { get; }

    /// <summary>
    /// Signs an agent's PKCS#10 request. The requested subject and extensions are ignored: the certificate names the
    /// agent (<c>CN</c> = agent id) and is for client authentication only.
    /// </summary>
    /// <exception cref="InvalidCertificateRequestException">Malformed request, bad signature or weak key.</exception>
    IssuedCertificate IssueAgentCertificate(ReadOnlyMemory<byte> csrDer, Guid agentId);
}

public sealed record IssuedCertificate(byte[] Der, string Thumbprint, string SerialNumber, DateTimeOffset NotBefore, DateTimeOffset NotAfter);

public sealed class InvalidCertificateRequestException(string message) : Exception(message);

/// <summary>Creation and listing of enrollment tokens (UI, administrators only).</summary>
public interface IEnrollmentTokens
{
    /// <summary>Creates a token. Its clear value is returned here only: the database keeps its hash.</summary>
    Task<CreatedEnrollmentToken> CreateAsync(string? label, Guid createdBy, CancellationToken cancellationToken);

    /// <summary>Newest first. Never returns a token value or hash.</summary>
    Task<IReadOnlyList<EnrollmentTokenDto>> ListAsync(CancellationToken cancellationToken);
}

/// <param name="Token">Shown once; never logged nor stored.</param>
/// <param name="CaFingerprint">For the installation command: the agent checks it before sending the token.</param>
public sealed record CreatedEnrollmentToken(Guid Id, string Token, string Label, DateTimeOffset ExpiresAt, string CaFingerprint);

public sealed record EnrollmentTokenDto(
    Guid Id,
    string Label,
    Guid CreatedBy,
    string? CreatedByName,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? ConsumedAt,
    Guid? ConsumedByAgentId,
    EnrollmentTokenState State);

/// <summary>The <c>Enroll</c> RPC: the only call of the agents channel without a client certificate.</summary>
public interface IAgentEnrollment
{
    Task<EnrollmentResult> EnrollAsync(EnrollmentRequest request, CancellationToken cancellationToken);
}

/// <param name="Token">Clear token sent by the agent; never logged.</param>
public sealed record EnrollmentRequest(string Token, ReadOnlyMemory<byte> CsrDer, AgentDescription Description);

public sealed record EnrollmentResult(EnrollmentOutcome Outcome, Guid AgentId, byte[] CertificateDer, byte[] CaCertificateDer)
{
    public static EnrollmentResult Refused(EnrollmentOutcome outcome) => new(outcome, Guid.Empty, [], []);
}

public enum EnrollmentOutcome
{
    Enrolled,

    /// <summary>Unknown, expired or already consumed: the caller is not told which (PROTOCOL.md).</summary>
    InvalidToken,

    /// <summary>The token is valid but the certificate request is not acceptable; the token stays usable.</summary>
    InvalidRequest,
}

/// <summary>Enrollment token values: 256 random bits, URL-safe, and their stored SHA-256 hash.</summary>
public static class EnrollmentTokenSecret
{
    public const int ByteLength = 32;

    /// <summary>Upper bound of a token as accepted from the network, well above the generated length.</summary>
    public const int MaxLength = 128;

    public static string Generate() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(ByteLength))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string Hash(string token)
    {
        ArgumentNullException.ThrowIfNull(token);
        return Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)));
    }
}

/// <summary>
/// <c>AgentGateway.RenewCertificate</c> and the retirement of replaced certificates (SECURITY.md S3). An agent holds
/// one valid certificate, plus at most one successor until it uses it.
/// </summary>
public interface IAgentCertificateRenewal
{
    /// <summary>Signs a new certificate when the presented one is within the renewal window.</summary>
    Task<CertificateRenewalResult> RenewAsync(CertificateRenewalRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// The agent authenticated with <paramref name="thumbprint"/>: every other certificate of the agent is revoked
    /// (its predecessor, or a successor it never received).
    /// </summary>
    Task RetireOthersAsync(Guid agentId, string thumbprint, CancellationToken cancellationToken);
}

/// <param name="AgentId">From the client certificate, never from the request (S19).</param>
/// <param name="Thumbprint">SHA-256 of the presented client certificate, upper-case hex.</param>
/// <param name="PublicKeyInfo">SubjectPublicKeyInfo of the presented certificate: the new key must differ.</param>
public sealed record CertificateRenewalRequest(Guid AgentId, string Thumbprint, ReadOnlyMemory<byte> PublicKeyInfo, ReadOnlyMemory<byte> CsrDer);

public sealed record CertificateRenewalResult(CertificateRenewalOutcome Outcome, byte[] CertificateDer)
{
    public static CertificateRenewalResult Refused(CertificateRenewalOutcome outcome) => new(outcome, []);
}

public enum CertificateRenewalOutcome
{
    Renewed,

    /// <summary>More than the renewal window remains on the presented certificate.</summary>
    NotDue,

    /// <summary>Malformed request, weak key, or the key of the presented certificate.</summary>
    InvalidRequest,

    /// <summary>The agent or the presented certificate was revoked meanwhile.</summary>
    NotActive,
}
