using BackupHub.Application.Tenants;
using Microsoft.AspNetCore.DataProtection;

namespace BackupHub.Infrastructure.Tenants;

/// <summary>
/// A sub-key per tenant and purpose, derived from the instance's Data Protection keys: the tenant id is part of the
/// purpose chain, so a value protected for one tenant fails to decrypt in another (S19).
/// </summary>
internal sealed class TenantDataProtector(IDataProtectionProvider provider, ITenantContext tenant) : ITenantDataProtector
{
    private const string Root = "BackupHub.TenantSecrets";

    public string Protect(string purpose, string plaintext)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        return Create(purpose).Protect(plaintext);
    }

    public string Unprotect(string purpose, string protectedValue)
    {
        ArgumentNullException.ThrowIfNull(protectedValue);
        return Create(purpose).Unprotect(protectedValue);
    }

    private IDataProtector Create(string purpose)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
        return provider.CreateProtector(Root, tenant.TenantId.ToString("N"), purpose);
    }
}
