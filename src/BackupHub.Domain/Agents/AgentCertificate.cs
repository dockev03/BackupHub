namespace BackupHub.Domain.Agents;

/// <summary>A client certificate issued to an agent by the internal CA. An agent has several over time (renewals).</summary>
public sealed class AgentCertificate
{
    /// <summary>Length of the hex SHA-256 thumbprint.</summary>
    public const int ThumbprintLength = 64;

    public const int SerialNumberMaxLength = 64;

    private AgentCertificate()
    {
    }

    public Guid Id { get; private init; }

    public Guid TenantId { get; private init; }

    public Guid AgentId { get; private init; }

    /// <summary>SHA-256 of the DER certificate, upper-case hex.</summary>
    public string Thumbprint { get; private init; } = string.Empty;

    /// <summary>Upper-case hex.</summary>
    public string SerialNumber { get; private init; } = string.Empty;

    public DateTimeOffset NotBefore { get; private init; }

    public DateTimeOffset NotAfter { get; private init; }

    public DateTimeOffset? RevokedAt { get; private set; }

    public bool IsRevoked => RevokedAt is not null;

    public static AgentCertificate Create(Guid id, Guid agentId, string thumbprint, string serialNumber, DateTimeOffset notBefore, DateTimeOffset notAfter)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(thumbprint);
        ArgumentException.ThrowIfNullOrWhiteSpace(serialNumber);
        if (thumbprint.Length != ThumbprintLength)
        {
            throw new ArgumentException("The thumbprint must be a hex SHA-256 value.", nameof(thumbprint));
        }

        if (serialNumber.Length > SerialNumberMaxLength)
        {
            throw new ArgumentException("The serial number is too long.", nameof(serialNumber));
        }

        if (notAfter <= notBefore)
        {
            throw new ArgumentException("The certificate must end after it starts.", nameof(notAfter));
        }

        return new AgentCertificate
        {
            Id = id,
            AgentId = agentId,
            Thumbprint = thumbprint.ToUpperInvariant(),
            SerialNumber = serialNumber.ToUpperInvariant(),
            NotBefore = notBefore.ToUniversalTime(),
            NotAfter = notAfter.ToUniversalTime(),
        };
    }

    /// <summary>The certificate is refused from now on (agent revoked, or replaced by a renewal). Keeps the first date.</summary>
    public void Revoke(DateTimeOffset now) => RevokedAt ??= now.ToUniversalTime();

    /// <summary>Less than <paramref name="window"/> remains before expiry: the agent may ask for a new certificate.</summary>
    public bool IsRenewalDue(DateTimeOffset now, TimeSpan window) => NotAfter - now.ToUniversalTime() < window;
}
