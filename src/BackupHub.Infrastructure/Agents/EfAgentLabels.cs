using System.Globalization;
using BackupHub.Application.Agents;
using BackupHub.Application.Audit;
using BackupHub.Domain.Agents;
using BackupHub.Domain.Audit;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BackupHub.Infrastructure.Agents;

/// <summary>Groups and tags of the tenant in scope (S19: the global query filter and the save interceptor).</summary>
internal sealed class EfAgentLabels(BackupHubDbContext db, TimeProvider timeProvider, IAuditLog audit) : IAgentLabels
{
    public async Task<IReadOnlyList<AgentLabelDto>> ListAsync(AgentLabelKind kind, CancellationToken cancellationToken) =>
        await db.AgentLabels.AsNoTracking()
            .Where(l => l.Kind == kind)
            .OrderBy(l => l.Name)
            .ThenBy(l => l.Id)
            .Select(l => new AgentLabelDto(l.Id, l.Name, l.Color, db.AgentLabelAssignments.Count(a => a.LabelId == l.Id)))
            .ToListAsync(cancellationToken);

    public async Task<AgentLabelResult> CreateAsync(AgentLabelKind kind, string name, string? color, Guid userId, CancellationToken cancellationToken)
    {
        if (await db.AgentLabels.CountAsync(l => l.Kind == kind, cancellationToken) >= AgentLabel.MaxPerKind)
        {
            return AgentLabelResult.Of(AgentLabelOutcome.LimitReached);
        }

        var now = timeProvider.GetUtcNow();
        var label = AgentLabel.Create(Guid.CreateVersion7(now), kind, name, color, now);
        if (await NameTakenAsync(kind, label.Name, null, cancellationToken))
        {
            return AgentLabelResult.Of(AgentLabelOutcome.DuplicateName);
        }

        db.AgentLabels.Add(label);
        if (!await TrySaveAsync(cancellationToken))
        {
            return AgentLabelResult.Of(AgentLabelOutcome.DuplicateName);
        }

        await WriteAuditAsync(AuditAction.AgentLabelCreated, userId, kind, label, null);
        return new AgentLabelResult(AgentLabelOutcome.Done, new AgentLabelDto(label.Id, label.Name, label.Color, 0));
    }

    public async Task<AgentLabelResult> UpdateAsync(AgentLabelKind kind, Guid labelId, string name, string? color, Guid userId, CancellationToken cancellationToken)
    {
        var label = await db.AgentLabels.SingleOrDefaultAsync(l => l.Id == labelId && l.Kind == kind, cancellationToken);
        if (label is null)
        {
            return AgentLabelResult.Of(AgentLabelOutcome.NotFound);
        }

        label.Update(name, color);
        if (await NameTakenAsync(kind, label.Name, label.Id, cancellationToken))
        {
            db.Entry(label).State = EntityState.Detached;
            return AgentLabelResult.Of(AgentLabelOutcome.DuplicateName);
        }

        if (!await TrySaveAsync(cancellationToken))
        {
            return AgentLabelResult.Of(AgentLabelOutcome.DuplicateName);
        }

        await WriteAuditAsync(AuditAction.AgentLabelUpdated, userId, kind, label, null);
        var count = await db.AgentLabelAssignments.CountAsync(a => a.LabelId == label.Id, cancellationToken);
        return new AgentLabelResult(AgentLabelOutcome.Done, new AgentLabelDto(label.Id, label.Name, label.Color, count));
    }

    public async Task<AgentLabelOutcome> DeleteAsync(AgentLabelKind kind, Guid labelId, Guid userId, CancellationToken cancellationToken)
    {
        var label = await db.AgentLabels.SingleOrDefaultAsync(l => l.Id == labelId && l.Kind == kind, cancellationToken);
        if (label is null)
        {
            return AgentLabelOutcome.NotFound;
        }

        var agents = await db.AgentLabelAssignments.CountAsync(a => a.LabelId == labelId, cancellationToken);
        db.AgentLabels.Remove(label);
        await db.SaveChangesAsync(cancellationToken);
        await WriteAuditAsync(AuditAction.AgentLabelDeleted, userId, kind, label, new Dictionary<string, string>
        {
            ["agents"] = agents.ToString(CultureInfo.InvariantCulture),
        });
        return AgentLabelOutcome.Done;
    }

    public async Task<AgentLabelOutcome> AssignAsync(AgentLabelKind kind, Guid agentId, IReadOnlyCollection<Guid> labelIds, Guid userId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(labelIds);
        var agent = await db.Agents.AsNoTracking().SingleOrDefaultAsync(a => a.Id == agentId, cancellationToken);
        if (agent is null)
        {
            return AgentLabelOutcome.NotFound;
        }

        var wanted = labelIds.Distinct().ToList();
        var known = await db.AgentLabels.AsNoTracking()
            .Where(l => l.Kind == kind && wanted.Contains(l.Id))
            .Select(l => l.Id)
            .ToListAsync(cancellationToken);
        if (known.Count != wanted.Count)
        {
            return AgentLabelOutcome.UnknownLabel;
        }

        var current = await (
            from assignment in db.AgentLabelAssignments
            join label in db.AgentLabels on assignment.LabelId equals label.Id
            where assignment.AgentId == agentId && label.Kind == kind
            select assignment)
            .ToListAsync(cancellationToken);

        var removed = current.Where(a => !wanted.Contains(a.LabelId)).ToList();
        var added = wanted.Where(id => current.All(a => a.LabelId != id)).ToList();
        if (removed.Count == 0 && added.Count == 0)
        {
            return AgentLabelOutcome.Done;
        }

        db.AgentLabelAssignments.RemoveRange(removed);
        db.AgentLabelAssignments.AddRange(added.Select(id => AgentLabelAssignment.Create(agentId, id)));
        await db.SaveChangesAsync(cancellationToken);
        await audit.WriteAsync(
            new AuditEvent(AuditAction.AgentLabelsAssigned, true)
            {
                UserId = userId,
                AgentId = agentId,
                Target = agent.Name,
                Details = new Dictionary<string, string>
                {
                    ["kind"] = kind.ToString(),
                    ["labels"] = wanted.Count.ToString(CultureInfo.InvariantCulture),
                },
            },
            CancellationToken.None);
        return AgentLabelOutcome.Done;
    }

    private Task<bool> NameTakenAsync(AgentLabelKind kind, string name, Guid? exceptId, CancellationToken cancellationToken)
    {
        var lowered = name.ToLowerInvariant();
#pragma warning disable CA1862 // Translated to lower(...) in SQL: StringComparison cannot be translated.
        return db.AgentLabels.AnyAsync(l => l.Kind == kind && l.Id != exceptId && l.Name.ToLower() == lowered, cancellationToken);
#pragma warning restore CA1862
    }

    /// <summary>False when the unique index of names refused the write (a concurrent request took the name).</summary>
    private async Task<bool> TrySaveAsync(CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            return false;
        }
    }

    private Task WriteAuditAsync(AuditAction action, Guid userId, AgentLabelKind kind, AgentLabel label, Dictionary<string, string>? extra)
    {
        var details = new Dictionary<string, string>
        {
            ["kind"] = kind.ToString(),
            ["labelId"] = label.Id.ToString(),
        };
        foreach (var (key, value) in extra ?? [])
        {
            details[key] = value;
        }

        return audit.WriteAsync(new AuditEvent(action, true) { UserId = userId, Target = label.Name, Details = details }, CancellationToken.None);
    }
}
