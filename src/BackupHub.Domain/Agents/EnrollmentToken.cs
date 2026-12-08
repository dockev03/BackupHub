namespace BackupHub.Domain.Agents;

/// <summary>
/// A one-time, short-lived secret that lets one agent enrol (SECURITY.md S3). Only its SHA-256 hash is stored: the
/// clear token is shown once, when it is created.
/// </summary>
public sealed class EnrollmentToken
{
    public const int LabelMaxLength = 128;

    /// <summary>Length of the hex SHA-256 hash.</summary>
    public const int HashLength = 64;

    private EnrollmentToken()
    {
    }

    public Guid Id { get; private init; }

    public Guid TenantId { get; private init; }

    public string TokenHash { get; private init; } = string.Empty;

    public string Label { get; private init; } = string.Empty;

    /// <summary>The user who created it. Not a foreign key: the token outlives the account in the history.</summary>
    public Guid CreatedBy { get; private init; }

    public DateTimeOffset CreatedAt { get; private init; }

    public DateTimeOffset ExpiresAt { get; private init; }

    public DateTimeOffset? ConsumedAt { get; private set; }

    public Guid? ConsumedByAgentId { get; private set; }

    public static EnrollmentToken Create(Guid id, string tokenHash, string? label, Guid createdBy, DateTimeOffset now, TimeSpan lifetime)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenHash);
        if (tokenHash.Length != HashLength)
        {
            throw new ArgumentException("The token hash must be a hex SHA-256 value.", nameof(tokenHash));
        }

        if (lifetime <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(lifetime), lifetime, "The lifetime must be positive.");
        }

        var trimmed = label?.Trim() ?? string.Empty;
        if (trimmed.Length > LabelMaxLength)
        {
            throw new ArgumentException($"The label is limited to {LabelMaxLength} characters.", nameof(label));
        }

        return new EnrollmentToken
        {
            Id = id,
            TokenHash = tokenHash,
            Label = trimmed,
            CreatedBy = createdBy,
            CreatedAt = now.ToUniversalTime(),
            ExpiresAt = now.ToUniversalTime().Add(lifetime),
        };
    }

    public EnrollmentTokenState StateAt(DateTimeOffset now) =>
        ConsumedAt is not null ? EnrollmentTokenState.Consumed
        : now >= ExpiresAt ? EnrollmentTokenState.Expired
        : EnrollmentTokenState.Usable;

    public bool IsUsable(DateTimeOffset now) => StateAt(now) == EnrollmentTokenState.Usable;

    /// <summary>Marks the token as used by <paramref name="agentId"/>; a token is consumed once only.</summary>
    /// <exception cref="InvalidOperationException">The token is expired or already consumed.</exception>
    public void Consume(Guid agentId, DateTimeOffset now)
    {
        if (!IsUsable(now))
        {
            throw new InvalidOperationException("The enrollment token is expired or already consumed.");
        }

        ConsumedAt = now.ToUniversalTime();
        ConsumedByAgentId = agentId;
    }
}

public enum EnrollmentTokenState
{
    Usable,
    Expired,
    Consumed,
}
