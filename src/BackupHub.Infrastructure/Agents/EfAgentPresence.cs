using BackupHub.Application.Agents;
using BackupHub.Domain.Agents;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BackupHub.Infrastructure.Agents;

/// <summary>
/// Updates an agent from its stream. The context lives as long as the stream: the tracker is cleared after each
/// message so a long-lived stream does not accumulate entities.
/// </summary>
internal sealed class EfAgentPresence(BackupHubDbContext db, TimeProvider timeProvider) : IAgentPresence
{
    public Task<bool> HelloAsync(Guid agentId, AgentDescription description, AgentLocalConfiguration configuration, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(description);
        ArgumentNullException.ThrowIfNull(configuration);
        return UpdateAsync(agentId, agent =>
        {
            agent.Describe(description);
            agent.Declare(configuration);
        }, cancellationToken);
    }

    public Task<bool> HeartbeatAsync(Guid agentId, CancellationToken cancellationToken) =>
        UpdateAsync(agentId, static _ => { }, cancellationToken);

    public Task<bool> IsActiveAsync(Guid agentId, CancellationToken cancellationToken) =>
        db.Agents.AsNoTracking().AnyAsync(a => a.Id == agentId && a.Status == AgentStatus.Active, cancellationToken);

    private async Task<bool> UpdateAsync(Guid agentId, Action<Agent> update, CancellationToken cancellationToken)
    {
        try
        {
            // Filtered on the tenant in scope: an agent of another tenant is not found.
            var agent = await db.Agents.SingleOrDefaultAsync(a => a.Id == agentId && a.Status == AgentStatus.Active, cancellationToken);
            if (agent is null)
            {
                return false;
            }

            update(agent);
            agent.MarkSeen(timeProvider.GetUtcNow());
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }
}
