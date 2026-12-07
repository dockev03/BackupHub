using BackupHub.Application.Tenants;

namespace BackupHub.Infrastructure.Tenants;

/// <summary>Scoped holder of the tenant of the current request or job.</summary>
internal sealed class TenantContext : ITenantContext, ITenantScope
{
    private Guid? _tenantId;

    public bool IsResolved => _tenantId is not null;

    public Guid TenantId => _tenantId ?? throw new TenantNotResolvedException();

    public void Enter(Guid tenantId)
    {
        if (tenantId == Guid.Empty)
        {
            throw new ArgumentException("A tenant id is required.", nameof(tenantId));
        }

        if (_tenantId is { } current && current != tenantId)
        {
            throw new TenantViolationException("The tenant of a scope cannot change.");
        }

        _tenantId = tenantId;
    }
}

/// <summary>Never resolved: used when a context is built without a request (design time).</summary>
internal sealed class UnresolvedTenantContext : ITenantContext
{
    public bool IsResolved => false;

    public Guid TenantId => throw new TenantNotResolvedException();
}

/// <summary>The claim carrying the tenant in the session cookie.</summary>
public static class TenantClaims
{
    public const string Type = "tenant_id";
}
