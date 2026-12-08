using System.Globalization;
using BackupHub.Application.Agents;
using BackupHub.Application.Audit;
using BackupHub.Domain.Agents;
using BackupHub.Domain.Audit;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace BackupHub.Infrastructure.Agents;

internal sealed class EfEnrollmentTokens(
    BackupHubDbContext db,
    ICertificateAuthority authority,
    IOptions<AgentsOptions> options,
    TimeProvider timeProvider,
    IAuditLog audit) : IEnrollmentTokens
{
    /// <summary>The list shows the most recent tokens only.</summary>
    internal const int ListLimit = 200;

    public async Task<CreatedEnrollmentToken> CreateAsync(string? label, Guid createdBy, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var token = EnrollmentTokenSecret.Generate();
        var entity = EnrollmentToken.Create(
            Guid.CreateVersion7(now),
            EnrollmentTokenSecret.Hash(token),
            label,
            createdBy,
            now,
            options.Value.EnrollmentTokenLifetime);
        db.EnrollmentTokens.Add(entity);
        await db.SaveChangesAsync(cancellationToken);

        await audit.WriteAsync(
            new AuditEvent(AuditAction.EnrollmentTokenCreated, true)
            {
                UserId = createdBy,
                Target = entity.Label.Length > 0 ? entity.Label : null,
                Details = new Dictionary<string, string>
                {
                    ["tokenId"] = entity.Id.ToString(),
                    ["expiresAt"] = entity.ExpiresAt.ToString("O", CultureInfo.InvariantCulture),
                },
            },
            cancellationToken);

        return new CreatedEnrollmentToken(entity.Id, token, entity.Label, entity.ExpiresAt, authority.Fingerprint);
    }

    public async Task<IReadOnlyList<EnrollmentTokenDto>> ListAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var rows = await (
                from token in db.EnrollmentTokens.AsNoTracking()
                join user in db.Users on token.CreatedBy equals user.Id into users
                from user in users.DefaultIfEmpty()
                orderby token.CreatedAt descending
                select new { Token = token, UserName = user == null ? null : user.UserName })
            .Take(ListLimit)
            .ToListAsync(cancellationToken);

        return rows.Select(row => new EnrollmentTokenDto(
                row.Token.Id,
                row.Token.Label,
                row.Token.CreatedBy,
                row.UserName,
                row.Token.CreatedAt,
                row.Token.ExpiresAt,
                row.Token.ConsumedAt,
                row.Token.ConsumedByAgentId,
                row.Token.StateAt(now)))
            .ToList();
    }
}
