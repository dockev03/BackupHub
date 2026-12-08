using System.Globalization;
using BackupHub.Application.Agents;
using BackupHub.Application.Audit;
using BackupHub.Domain.Audit;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BackupHub.Infrastructure.Agents;

/// <summary>
/// Revokes an agent of the tenant in scope (S19: an agent of another tenant is not found). The database is written
/// before the stream is closed: a stream that registers meanwhile reads the revoked status and ends itself.
/// </summary>
internal sealed class EfAgentRevocation(
    BackupHubDbContext db,
    IConnectedAgents connectedAgents,
    IAgentEvents events,
    TimeProvider timeProvider,
    IAuditLog audit) : IAgentRevocation
{
    public async Task<AgentRevocationOutcome> RevokeAsync(Guid agentId, Guid userId, CancellationToken cancellationToken)
    {
        var agent = await db.Agents.SingleOrDefaultAsync(a => a.Id == agentId, cancellationToken);
        if (agent is null)
        {
            return AgentRevocationOutcome.NotFound;
        }

        var now = timeProvider.GetUtcNow();
        var revoked = agent.Revoke();
        var certificates = await db.AgentCertificates
            .Where(c => c.AgentId == agentId && c.RevokedAt == null)
            .ToListAsync(cancellationToken);
        foreach (var certificate in certificates)
        {
            certificate.Revoke(now);
        }

        // One SaveChanges: the agent and its certificates change in one transaction.
        await db.SaveChangesAsync(cancellationToken);

        if (revoked)
        {
            await audit.WriteAsync(
                new AuditEvent(AuditAction.AgentRevoked, true)
                {
                    UserId = userId,
                    AgentId = agent.Id,
                    Target = agent.Name,
                    Details = new Dictionary<string, string>
                    {
                        ["certificates"] = certificates.Count.ToString(CultureInfo.InvariantCulture),
                    },
                },
                CancellationToken.None);
            events.Publish(new AgentPresenceEvent(agent.TenantId, agent.Id, AgentPresenceState.Revoked, now));
        }

        connectedAgents.Close(agent.Id, AgentStreamCloseReason.Revoked);
        return revoked ? AgentRevocationOutcome.Revoked : AgentRevocationOutcome.AlreadyRevoked;
    }
}
