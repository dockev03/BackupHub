using BackupHub.Application.Agents;
using BackupHub.Application.Audit;
using BackupHub.Domain.Agents;
using BackupHub.Domain.Audit;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BackupHub.Infrastructure.Agents;

/// <summary>
/// Lists, reads and renames the agents of the tenant in scope (the global query filter, S19). Online is the registry
/// of open streams: it is not stored.
/// </summary>
internal sealed class EfAgentDirectory(BackupHubDbContext db, IConnectedAgents connectedAgents, IAuditLog audit) : IAgentDirectory
{
    private const string LikeEscape = "\\";

    public async Task<IReadOnlyList<AgentSummaryDto>> ListAsync(AgentListFilter filter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var query = db.Agents.AsNoTracking();
        if (filter.GroupId is { } groupId)
        {
            query = query.Where(a => db.AgentLabelAssignments.Any(x => x.AgentId == a.Id && x.LabelId == groupId));
        }

        if (filter.TagId is { } tagId)
        {
            query = query.Where(a => db.AgentLabelAssignments.Any(x => x.AgentId == a.Id && x.LabelId == tagId));
        }

        if (filter.Search?.Trim() is { Length: > 0 } search)
        {
            var pattern = $"%{EscapeLike(search.Length > AgentListFilter.SearchMaxLength ? search[..AgentListFilter.SearchMaxLength] : search)}%";
            query = query.Where(a => EF.Functions.ILike(a.Name, pattern, LikeEscape) || EF.Functions.ILike(a.Hostname, pattern, LikeEscape));
        }

        var ordered = query.OrderBy(a => a.Name).ThenBy(a => a.Id);
        // The presence is not in the database: with a presence filter the cap applies after it.
        var agents = filter.Presence is null
            ? await ordered.Take(AgentListFilter.MaxResults).ToListAsync(cancellationToken)
            : await ordered.ToListAsync(cancellationToken);

        var selected = agents.Where(a => filter.Presence is null || PresenceOf(a) == filter.Presence).Take(AgentListFilter.MaxResults).ToList();
        var labels = await LabelsOfAsync(selected.Select(a => a.Id).ToList(), cancellationToken);
        return selected.Select(a => Summarize(a, labels)).ToList();
    }

    public async Task<AgentDetailDto?> GetAsync(Guid agentId, CancellationToken cancellationToken)
    {
        var agent = await db.Agents.AsNoTracking().SingleOrDefaultAsync(a => a.Id == agentId, cancellationToken);
        if (agent is null)
        {
            return null;
        }

        var labels = await LabelsOfAsync([agent.Id], cancellationToken);
        AgentCertificateDto? certificate = null;
        if (agent.Status == AgentStatus.Active)
        {
            certificate = await db.AgentCertificates.AsNoTracking()
                .Where(c => c.AgentId == agentId && c.RevokedAt == null)
                .OrderByDescending(c => c.NotAfter)
                .Select(c => new AgentCertificateDto(c.Thumbprint, c.SerialNumber, c.NotBefore, c.NotAfter))
                .FirstOrDefaultAsync(cancellationToken);
        }

        return new AgentDetailDto(
            Summarize(agent, labels),
            agent.OsVersion,
            agent.ResticVersion,
            agent.RcloneVersion,
            agent.AllowedRoots,
            agent.AvailableHooks,
            certificate);
    }

    public async Task<AgentRenameOutcome> RenameAsync(Guid agentId, string name, Guid userId, CancellationToken cancellationToken)
    {
        var agent = await db.Agents.SingleOrDefaultAsync(a => a.Id == agentId, cancellationToken);
        if (agent is null)
        {
            return AgentRenameOutcome.NotFound;
        }

        var previous = agent.Name;
        if (!agent.Rename(name))
        {
            return AgentRenameOutcome.Unchanged;
        }

        await db.SaveChangesAsync(cancellationToken);
        await audit.WriteAsync(
            new AuditEvent(AuditAction.AgentRenamed, true)
            {
                UserId = userId,
                AgentId = agent.Id,
                Target = agent.Name,
                Details = new Dictionary<string, string> { ["from"] = previous, ["to"] = agent.Name },
            },
            CancellationToken.None);
        return AgentRenameOutcome.Renamed;
    }

    private AgentPresence PresenceOf(Agent agent) =>
        agent.Status == AgentStatus.Revoked ? AgentPresence.Revoked
        : connectedAgents.IsConnected(agent.Id) ? AgentPresence.Online
        : AgentPresence.Offline;

    private AgentSummaryDto Summarize(Agent agent, ILookup<Guid, (AgentLabelKind Kind, AgentLabelRef Label)> labels)
    {
        var mine = labels[agent.Id].ToList();
        return new AgentSummaryDto(
            agent.Id,
            agent.Name,
            agent.Hostname,
            agent.Os,
            agent.Arch,
            agent.AgentVersion,
            PresenceOf(agent),
            agent.LastSeenAt,
            agent.EnrolledAt,
            mine.Where(l => l.Kind == AgentLabelKind.Group).Select(l => l.Label).ToList(),
            mine.Where(l => l.Kind == AgentLabelKind.Tag).Select(l => l.Label).ToList());
    }

    private async Task<ILookup<Guid, (AgentLabelKind Kind, AgentLabelRef Label)>> LabelsOfAsync(List<Guid> agentIds, CancellationToken cancellationToken)
    {
        var rows = await (
            from assignment in db.AgentLabelAssignments.AsNoTracking()
            join label in db.AgentLabels.AsNoTracking() on assignment.LabelId equals label.Id
            where agentIds.Contains(assignment.AgentId)
            orderby label.Name
            select new { assignment.AgentId, label.Kind, label.Id, label.Name, label.Color })
            .ToListAsync(cancellationToken);
        return rows.ToLookup(r => r.AgentId, r => (r.Kind, new AgentLabelRef(r.Id, r.Name, r.Color)));
    }

    private static string EscapeLike(string text) =>
        text.Replace(LikeEscape, LikeEscape + LikeEscape, StringComparison.Ordinal)
            .Replace("%", LikeEscape + "%", StringComparison.Ordinal)
            .Replace("_", LikeEscape + "_", StringComparison.Ordinal);
}
