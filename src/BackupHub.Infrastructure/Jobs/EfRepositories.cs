using BackupHub.Application.Audit;
using BackupHub.Application.Jobs;
using BackupHub.Application.Tenants;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Jobs;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BackupHub.Infrastructure.Jobs;

/// <summary>Repositories of the tenant in scope (S19). The password leaves only through the audited reveal (S5).</summary>
internal sealed class EfRepositories(
    BackupHubDbContext db,
    ITenantDataProtector protector,
    TimeProvider timeProvider,
    IAuditLog audit) : IRepositories
{
    public async Task<IReadOnlyList<RepositoryDto>> ListAsync(Guid? agentId, CancellationToken cancellationToken)
    {
        var query = db.Repositories.AsNoTracking();
        if (agentId is { } agent)
        {
            query = query.Where(r => r.AgentId == agent);
        }

        var repositories = await query.OrderBy(r => r.CreatedAt).ThenBy(r => r.Id).ToListAsync(cancellationToken);
        return [.. repositories.Select(ToDto)];
    }

    public async Task<RepositoryDto?> GetAsync(Guid id, CancellationToken cancellationToken) =>
        await db.Repositories.AsNoTracking().SingleOrDefaultAsync(r => r.Id == id, cancellationToken) is { } repository ? ToDto(repository) : null;

    public async Task<string?> RevealPasswordAsync(Guid id, Guid userId, CancellationToken cancellationToken)
    {
        var repository = await db.Repositories.SingleOrDefaultAsync(r => r.Id == id, cancellationToken);
        if (repository is null)
        {
            return null;
        }

        var password = protector.Unprotect(RepositoryPasswords.Purpose, repository.EncryptedPassword);
        repository.MarkRevealed(timeProvider.GetUtcNow());
        await db.SaveChangesAsync(cancellationToken);
        await audit.WriteAsync(
            new AuditEvent(AuditAction.RepositoryPasswordRevealed, true)
            {
                UserId = userId,
                AgentId = repository.AgentId,
                Target = repository.Path,
                Details = new Dictionary<string, string> { ["repositoryId"] = repository.Id.ToString() },
            },
            CancellationToken.None);
        return password;
    }

    private static RepositoryDto ToDto(Repository repository) =>
        new(repository.Id, repository.AgentId, repository.DestinationId, repository.Path, repository.CreatedAt, repository.PasswordRevealedAt, repository.InitializedAt);
}
