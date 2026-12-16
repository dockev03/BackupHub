namespace BackupHub.Application.Tenants;

/// <summary>
/// The tenant the current work belongs to. Closed by default: reading <see cref="TenantId"/> without a resolved
/// tenant throws. It comes from the session (claim set at sign-in), later from the agent certificate, and is given
/// explicitly by background jobs; never from the request (S19).
/// </summary>
public interface ITenantContext
{
    bool IsResolved { get; }

    /// <exception cref="TenantNotResolvedException">No tenant is resolved.</exception>
    Guid TenantId { get; }
}

/// <summary>Sets the tenant of the current scope, once. Entering another tenant afterwards is refused.</summary>
public interface ITenantScope
{
    void Enter(Guid tenantId);
}

/// <summary>
/// Platform-level lookups that run before a tenant is known (sign-in) or across tenants (first start). They bypass
/// the tenant filters on purpose, return identifiers or flags only, and are the only code allowed to do so (S19).
/// </summary>
public interface IPlatformUserDirectory
{
    /// <summary>Tenant of the account with this user name (instance-unique in v1), or null.</summary>
    Task<Guid?> ResolveTenantByUserNameAsync(string userName, CancellationToken cancellationToken);

    /// <summary>Tenant of the account with this id, or null.</summary>
    Task<Guid?> ResolveTenantByUserIdAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>Tenant of the account whose pending activation link has this hash, or null (10c-2).</summary>
    Task<Guid?> ResolveTenantByActivationTokenHashAsync(string tokenHash, CancellationToken cancellationToken);

    /// <summary>True once any account exists, in any tenant.</summary>
    Task<bool> AnyUserAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Platform-level lookups of the agents channel, made before a tenant is known (the <c>Enroll</c> RPC has no
/// certificate yet). Same rules as <see cref="IPlatformUserDirectory"/>: identifiers only (S19).
/// </summary>
public interface IPlatformAgentDirectory
{
    /// <summary>Tenant of the enrollment token with this hash, or null.</summary>
    Task<Guid?> ResolveTenantByEnrollmentTokenHashAsync(string tokenHash, CancellationToken cancellationToken);

    /// <summary>
    /// Owner of the client certificate with this SHA-256 thumbprint (upper-case hex), or null when the certificate is
    /// unknown, revoked, or its agent is not <c>Active</c>. Run at each connection of the agents channel (S3).
    /// </summary>
    Task<AgentCertificateOwner?> ResolveActiveAgentByCertificateAsync(string thumbprint, CancellationToken cancellationToken);
}

/// <summary>The agent and tenant a client certificate belongs to: identifiers only (S19).</summary>
public sealed record AgentCertificateOwner(Guid AgentId, Guid TenantId);

/// <summary>Encrypts a secret for the current tenant: another tenant cannot decrypt it (S19).</summary>
public interface ITenantDataProtector
{
    string Protect(string purpose, string plaintext);

    /// <exception cref="System.Security.Cryptography.CryptographicException">The value was not protected for this tenant and purpose.</exception>
    string Unprotect(string purpose, string protectedValue);
}

public sealed class TenantNotResolvedException()
    : InvalidOperationException("No tenant is resolved for the current operation.");

public sealed class TenantViolationException(string message) : InvalidOperationException(message);
