using System.Security.Cryptography;
using BackupHub.Application.Audit;
using BackupHub.Application.Destinations;
using BackupHub.Application.Tenants;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Destinations;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace BackupHub.Infrastructure.Destinations;

/// <summary>Destinations of the tenant in scope (S19: the global query filter and the save interceptor).</summary>
internal sealed class EfDestinations(
    BackupHubDbContext db,
    ITenantDataProtector protector,
    IOptions<GoogleOAuthOptions> google,
    TimeProvider timeProvider,
    IAuditLog audit) : IDestinations
{
    public async Task<IReadOnlyList<DestinationDto>> ListAsync(CancellationToken cancellationToken)
    {
        var destinations = await db.Destinations.AsNoTracking().OrderBy(d => d.Name).ThenBy(d => d.Id).ToListAsync(cancellationToken);
        return [.. destinations.Select(ToDto)];
    }

    public async Task<DestinationDto?> GetAsync(Guid id, CancellationToken cancellationToken) =>
        await db.Destinations.AsNoTracking().SingleOrDefaultAsync(d => d.Id == id, cancellationToken) is { } destination ? ToDto(destination) : null;

    public async Task<DestinationResult> CreateAsync(string name, string? rootFolder, string clientId, string clientSecret, Guid userId, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var config = new DestinationConfig(clientId, clientSecret, google.Value.Scope, null);
        var destination = Destination.Create(Guid.CreateVersion7(now), name, rootFolder, DestinationConfigCodec.Protect(protector, config), now);
        if (await NameTakenAsync(destination.Name, null, cancellationToken))
        {
            return DestinationResult.Of(DestinationOutcome.DuplicateName);
        }

        db.Destinations.Add(destination);
        if (!await TrySaveAsync(cancellationToken))
        {
            return DestinationResult.Of(DestinationOutcome.DuplicateName);
        }

        await WriteAuditAsync(AuditAction.DestinationCreated, userId, destination, null);
        return new DestinationResult(DestinationOutcome.Done, ToDto(destination));
    }

    public async Task<DestinationResult> UpdateAsync(Guid id, string name, string? rootFolder, Guid userId, CancellationToken cancellationToken)
    {
        var destination = await db.Destinations.SingleOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (destination is null)
        {
            return DestinationResult.Of(DestinationOutcome.NotFound);
        }

        var previousFolder = destination.RootFolder;
        destination.Update(name, rootFolder, timeProvider.GetUtcNow());
        // A repository's path was fixed with the folder of its time: changing the folder would hide the backups.
        if (destination.RootFolder != previousFolder && await db.Repositories.AnyAsync(r => r.DestinationId == id, cancellationToken))
        {
            db.Entry(destination).State = EntityState.Detached;
            return DestinationResult.Of(DestinationOutcome.HasRepositories);
        }

        if (await NameTakenAsync(destination.Name, destination.Id, cancellationToken))
        {
            db.Entry(destination).State = EntityState.Detached;
            return DestinationResult.Of(DestinationOutcome.DuplicateName);
        }

        if (!await TrySaveAsync(cancellationToken))
        {
            return DestinationResult.Of(DestinationOutcome.DuplicateName);
        }

        await WriteAuditAsync(AuditAction.DestinationUpdated, userId, destination, null);
        return new DestinationResult(DestinationOutcome.Done, ToDto(destination));
    }

    public async Task<DestinationOutcome> DeleteAsync(Guid id, Guid userId, CancellationToken cancellationToken)
    {
        var destination = await db.Destinations.SingleOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (destination is null)
        {
            return DestinationOutcome.NotFound;
        }

        if (await db.BackupJobs.AnyAsync(j => j.DestinationId == id, cancellationToken))
        {
            return DestinationOutcome.InUse;
        }

        // Deleting the destination would lose the repositories' passwords: they hold backups (decision 04b).
        if (await db.Repositories.AnyAsync(r => r.DestinationId == id, cancellationToken))
        {
            return DestinationOutcome.HasRepositories;
        }

        db.Destinations.Remove(destination);
        await db.SaveChangesAsync(cancellationToken);
        await WriteAuditAsync(AuditAction.DestinationDeleted, userId, destination, null);
        return DestinationOutcome.Done;
    }

    public async Task<DestinationResult> SetTokenAsync(Guid id, RcloneToken token, Guid userId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(token);
        var destination = await db.Destinations.SingleOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (destination is null)
        {
            return DestinationResult.Of(DestinationOutcome.NotFound);
        }

        var config = DestinationConfigCodec.Unprotect(protector, destination.EncryptedRcloneConfig) with { TokenJson = token.ToRcloneJson() };
        destination.SetConfiguration(DestinationConfigCodec.Protect(protector, config), connected: true, timeProvider.GetUtcNow());
        await db.SaveChangesAsync(cancellationToken);
        await WriteAuditAsync(AuditAction.DestinationAuthorized, userId, destination, new Dictionary<string, string> { ["method"] = "paste" });
        return new DestinationResult(DestinationOutcome.Done, ToDto(destination));
    }

    private DestinationDto ToDto(Destination destination)
    {
        string clientId = string.Empty, scope = string.Empty;
        DateTimeOffset? expiresAt = null;
        try
        {
            var config = DestinationConfigCodec.Unprotect(protector, destination.EncryptedRcloneConfig);
            clientId = config.ClientId;
            scope = config.Scope;
            if (RcloneTokenParser.TryParse(config.TokenJson, timeProvider.GetUtcNow(), out var token, out _))
            {
                expiresAt = token!.Expiry;
            }
        }
        catch (CryptographicException)
        {
            // The Data Protection keys were lost: the destination stays listed (and deletable), its details are unreadable.
        }

        return new DestinationDto(
            destination.Id,
            destination.Name,
            destination.Type,
            destination.RootFolder,
            destination.Status,
            clientId,
            scope,
            destination.Status == DestinationStatus.Connected,
            expiresAt,
            destination.CreatedAt,
            destination.UpdatedAt);
    }

    private Task<bool> NameTakenAsync(string name, Guid? exceptId, CancellationToken cancellationToken)
    {
        var lowered = name.ToLowerInvariant();
#pragma warning disable CA1862 // Translated to lower(...) in SQL: StringComparison cannot be translated.
        return db.Destinations.AnyAsync(d => d.Id != exceptId && d.Name.ToLower() == lowered, cancellationToken);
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

    private Task WriteAuditAsync(AuditAction action, Guid userId, Destination destination, Dictionary<string, string>? extra)
    {
        var details = new Dictionary<string, string>
        {
            ["destinationId"] = destination.Id.ToString(),
            ["type"] = destination.Type.ToString(),
        };
        foreach (var (key, value) in extra ?? [])
        {
            details[key] = value;
        }

        return audit.WriteAsync(new AuditEvent(action, true) { UserId = userId, Target = destination.Name, Details = details }, CancellationToken.None);
    }
}
