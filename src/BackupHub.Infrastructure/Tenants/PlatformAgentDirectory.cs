using BackupHub.Application.Tenants;
using BackupHub.Domain.Agents;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BackupHub.Infrastructure.Tenants;

/// <summary>Bypasses the tenant filters to find which tenant an enrollment token belongs to (S19): an id, never an entity.</summary>
internal sealed class PlatformAgentDirectory(BackupHubDbContext db) : IPlatformAgentDirectory
{
    public async Task<Guid?> ResolveTenantByEnrollmentTokenHashAsync(string tokenHash, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tokenHash);
        return await db.EnrollmentTokens.IgnoreQueryFilters().AsNoTracking()
            .Where(t => t.TokenHash == tokenHash)
            .Select(t => (Guid?)t.TenantId)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<AgentCertificateOwner?> ResolveActiveAgentByCertificateAsync(string thumbprint, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(thumbprint);
        return await (
                from certificate in db.AgentCertificates.IgnoreQueryFilters().AsNoTracking()
                join agent in db.Agents.IgnoreQueryFilters().AsNoTracking() on certificate.AgentId equals agent.Id
                where certificate.Thumbprint == thumbprint
                    && certificate.RevokedAt == null
                    && agent.Status == AgentStatus.Active
                    && agent.TenantId == certificate.TenantId
                select new AgentCertificateOwner(agent.Id, agent.TenantId))
            .FirstOrDefaultAsync(cancellationToken);
    }
}
