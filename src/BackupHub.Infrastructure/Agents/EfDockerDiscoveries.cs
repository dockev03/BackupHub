using BackupHub.Application.Agents;
using BackupHub.Application.Audit;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Databases;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BackupHub.Infrastructure.Agents;

/// <summary>
/// The Docker discoveries of the agents of the tenant in scope (F02, S19: global query filter and save interceptor).
/// Each request to an agent is audited; only a valid answer replaces the stored discovery.
/// </summary>
internal sealed class EfDockerDiscoveries(BackupHubDbContext db, IAgentCommands commands, IAuditLog audit, TimeProvider timeProvider) : IDockerDiscoveries
{
    public async Task<DockerDiscoveryDto?> GetAsync(Guid agentId, CancellationToken cancellationToken)
    {
        var discovery = await db.DockerDiscoveries.AsNoTracking().SingleOrDefaultAsync(d => d.AgentId == agentId, cancellationToken);
        return discovery is null ? null : ToDto(discovery);
    }

    public async Task<DockerDiscoveryAttempt> DiscoverAsync(Guid agentId, Guid userId, CancellationToken cancellationToken)
    {
        var agent = await db.Agents.AsNoTracking().Where(a => a.Id == agentId).Select(a => new { a.Id, a.TenantId, a.Name }).SingleOrDefaultAsync(cancellationToken);
        if (agent is null)
        {
            return new DockerDiscoveryAttempt(DockerDiscoveryOutcome.AgentNotFound);
        }

        var answer = await commands.DiscoverDockerAsync(agent.TenantId, agent.Id, new DiscoverDockerRequest(), cancellationToken);
        var result = await ToResultAsync(agent.Id, agent.TenantId, answer, cancellationToken);
        var details = new Dictionary<string, string>(StringComparer.Ordinal) { ["result"] = result.Outcome.ToString() };
        if (result.Discovery is { } found)
        {
            details["containers"] = found.Containers.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
            details["projects"] = found.Projects.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        await audit.WriteAsync(
            new AuditEvent(AuditAction.DockerDiscoveryRequested, result.Outcome == DockerDiscoveryOutcome.Discovered)
            {
                UserId = userId,
                AgentId = agent.Id,
                Target = agent.Name,
                Details = details,
            },
            CancellationToken.None);
        return result;
    }

    private async Task<DockerDiscoveryAttempt> ToResultAsync(Guid agentId, Guid tenantId, AgentCommandResult answer, CancellationToken cancellationToken)
    {
        if (answer.Reply is not { } reply)
        {
            return new DockerDiscoveryAttempt(answer.Failure switch
            {
                AgentCommandFailure.Offline or AgentCommandFailure.Disconnected => DockerDiscoveryOutcome.AgentOffline,
                AgentCommandFailure.TimedOut => DockerDiscoveryOutcome.AgentTimeout,
                AgentCommandFailure.QueueFull => DockerDiscoveryOutcome.AgentBusy,
                _ => DockerDiscoveryOutcome.InvalidResponse,
            });
        }

        switch (reply.Status)
        {
            case AgentReplyStatus.Disabled:
                return new DockerDiscoveryAttempt(DockerDiscoveryOutcome.DockerDisabled);
            case AgentReplyStatus.Busy:
                return new DockerDiscoveryAttempt(DockerDiscoveryOutcome.AgentBusy);
            case AgentReplyStatus.Internal:
                return new DockerDiscoveryAttempt(DockerDiscoveryOutcome.DockerFailed, Message: reply.Message);
            case AgentReplyStatus.Ok when reply.Docker is not null:
                break;
            default:
                return new DockerDiscoveryAttempt(DockerDiscoveryOutcome.InvalidResponse);
        }

        var docker = reply.Docker;
        var discovery = DockerDiscovery.TryCreate(agentId, tenantId, timeProvider.GetUtcNow(), docker.DockerVersion, docker.Truncated, docker.Containers, docker.Projects);
        if (discovery is null)
        {
            return new DockerDiscoveryAttempt(DockerDiscoveryOutcome.InvalidResponse);
        }

        if (await db.DockerDiscoveries.SingleOrDefaultAsync(d => d.AgentId == agentId, cancellationToken) is { } stored)
        {
            stored.ReplaceWith(discovery);
            discovery = stored;
        }
        else
        {
            db.DockerDiscoveries.Add(discovery);
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException) when (db.Entry(discovery).State == EntityState.Added)
        {
            // Another discovery of the same agent was stored meanwhile: this newer one replaces it.
            db.Entry(discovery).State = EntityState.Detached;
            var concurrent = await db.DockerDiscoveries.SingleAsync(d => d.AgentId == agentId, cancellationToken);
            concurrent.ReplaceWith(discovery);
            await db.SaveChangesAsync(cancellationToken);
            discovery = concurrent;
        }

        return new DockerDiscoveryAttempt(DockerDiscoveryOutcome.Discovered, ToDto(discovery));
    }

    private static DockerDiscoveryDto ToDto(DockerDiscovery discovery) =>
        new(discovery.AgentId, discovery.CollectedAt, discovery.DockerVersion, discovery.Truncated, discovery.Containers, discovery.Projects);
}
