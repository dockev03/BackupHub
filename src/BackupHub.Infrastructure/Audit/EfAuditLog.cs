using BackupHub.Application.Audit;
using BackupHub.Application.Tenants;
using BackupHub.Domain.Audit;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BackupHub.Infrastructure.Audit;

/// <summary>
/// Writes each entry through its own short-lived context, so an audit write never flushes (or is lost with)
/// the pending changes of the request's context. The entry belongs to the resolved tenant, or is a platform event.
/// </summary>
internal sealed class EfAuditLog(
    IDbContextFactory<BackupHubDbContext> contextFactory,
    TimeProvider timeProvider,
    ITenantContext tenant,
    IAuditSource? source = null) : IAuditLog
{
    public async Task WriteAsync(AuditEvent auditEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(auditEvent);
        var entry = AuditEntry.Create(
            timeProvider.GetUtcNow(),
            auditEvent.Action,
            auditEvent.Success,
            auditEvent.UserId,
            auditEvent.AgentId,
            auditEvent.Target,
            source?.SourceIp,
            auditEvent.Details,
            tenant.IsResolved ? tenant.TenantId : null);

        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        db.AuditEntries.Add(entry);
        await db.SaveChangesAsync(cancellationToken);
    }
}

internal sealed class EfAuditQuery(BackupHubDbContext db) : IAuditQuery
{
    public async Task<PagedResult<AuditEntryDto>> ListAsync(AuditFilter filter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        if (filter.Page < 1 || filter.PageSize < 1 || filter.PageSize > AuditFilter.MaxPageSize)
        {
            throw new ArgumentOutOfRangeException(nameof(filter), "Page must be >= 1 and PageSize between 1 and the maximum.");
        }

        var query = db.AuditEntries.AsNoTracking();
        if (filter.Action is { } action)
        {
            query = query.Where(e => e.Action == action);
        }

        if (filter.Success is { } success)
        {
            query = query.Where(e => e.Success == success);
        }

        if (filter.From is { } from)
        {
            var fromUtc = from.ToUniversalTime();
            query = query.Where(e => e.Timestamp >= fromUtc);
        }

        if (filter.To is { } to)
        {
            var toUtc = to.ToUniversalTime();
            query = query.Where(e => e.Timestamp < toUtc);
        }

        var total = await query.CountAsync(cancellationToken);
        var rows = await query
            .OrderByDescending(e => e.Timestamp).ThenByDescending(e => e.Id)
            .Skip((filter.Page - 1) * filter.PageSize)
            .Take(filter.PageSize)
            .GroupJoin(db.Users, e => e.UserId, u => (Guid?)u.Id, (e, users) => new { Entry = e, Users = users })
            .SelectMany(x => x.Users.DefaultIfEmpty(), (x, u) => new { x.Entry, UserName = u == null ? null : u.UserName })
            .ToListAsync(cancellationToken);

        var items = rows
            .OrderByDescending(r => r.Entry.Timestamp).ThenByDescending(r => r.Entry.Id)
            .Select(r => new AuditEntryDto(
                r.Entry.Id,
                r.Entry.Timestamp,
                r.Entry.UserId,
                r.UserName,
                r.Entry.AgentId,
                r.Entry.Action,
                r.Entry.Target,
                r.Entry.SourceIp,
                r.Entry.Success,
                r.Entry.GetDetails()))
            .ToList();

        return new PagedResult<AuditEntryDto>(items, filter.Page, filter.PageSize, total);
    }
}
