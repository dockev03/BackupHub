using System.Security.Cryptography;
using BackupHub.Application.Agents;
using BackupHub.Application.Audit;
using BackupHub.Application.Tenants;
using BackupHub.Application.Updates;
using BackupHub.Domain.Agents;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Updates;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace BackupHub.Infrastructure.Updates;

/// <summary>
/// Agent updates of the tenant in scope (10b-2, F41, S11, S19: global query filter). Packages live in
/// <c>&lt;PackageDirectory&gt;/&lt;tenant&gt;/&lt;package id&gt;</c>, owner only; the database keeps their signature and
/// checksum. An agent may read a package only while its own update to it waits or downloads. The end of an update is
/// audited. The context may live as long as an agent stream: the tracker is cleared after each call that tracks.
/// </summary>
internal sealed class EfAgentUpdates(
    BackupHubDbContext db,
    ITenantContext tenant,
    IAuditLog audit,
    IOptions<UpdatesOptions> options,
    TimeProvider timeProvider) : IAgentUpdates
{
    public const int MaxListed = 200;

    private const int BufferSize = 81920;

    private string TenantDirectory => Path.Combine(options.Value.PackageDirectory, tenant.TenantId.ToString("D"));

    public async Task<IReadOnlyList<UpdatePackageDto>> ListPackagesAsync(CancellationToken cancellationToken)
    {
        var packages = await db.AgentUpdatePackages.AsNoTracking().OrderByDescending(p => p.UploadedAt).ToListAsync(cancellationToken);
        return [.. packages.Select(UpdatePackageDto.From)];
    }

    public async Task<PackageUploadResult> UploadPackageAsync(Stream content, string signature, Guid userId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (AgentUpdatePackage.ReadSignature(signature) is not { } info)
        {
            return new PackageUploadResult(PackageUploadOutcome.InvalidSignature);
        }

        if (await db.AgentUpdatePackages.AnyAsync(p => p.Product == info.Product && p.Version == info.Version && p.Rid == info.Rid, cancellationToken))
        {
            return new PackageUploadResult(PackageUploadOutcome.Duplicate);
        }

        var id = Guid.CreateVersion7(timeProvider.GetUtcNow());
        CreateOwnerOnlyDirectory(TenantDirectory);
        var path = PackagePath(id);
        var staging = path + ".upload";
        long size = 0;
        byte[] sha256;
        try
        {
            var file = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows())
            {
                file.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var output = new FileStream(staging, file))
            {
                var buffer = new byte[BufferSize];
                int read;
                while ((read = await content.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    size += read;
                    if (size > options.Value.MaxPackageBytes)
                    {
                        break;
                    }

                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }

                await output.FlushAsync(cancellationToken);
            }

            sha256 = hash.GetHashAndReset();
            if (size == 0 || size > options.Value.MaxPackageBytes)
            {
                File.Delete(staging);
                return new PackageUploadResult(PackageUploadOutcome.InvalidSize);
            }

            File.Move(staging, path);
        }
        catch
        {
            File.Delete(staging);
            throw;
        }

        var package = AgentUpdatePackage.Create(
            id, tenant.TenantId, info, size, Convert.ToHexStringLower(sha256), signature.Replace("\r\n", "\n", StringComparison.Ordinal), userId, timeProvider.GetUtcNow());
        try
        {
            db.AgentUpdatePackages.Add(package);
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Another upload of the same package won the race (unique index).
            File.Delete(path);
            return new PackageUploadResult(PackageUploadOutcome.Duplicate);
        }
        finally
        {
            db.ChangeTracker.Clear();
        }

        return new PackageUploadResult(PackageUploadOutcome.Uploaded, UpdatePackageDto.From(package));
    }

    public async Task<PackageDeleteOutcome> DeletePackageAsync(Guid packageId, CancellationToken cancellationToken)
    {
        try
        {
            var package = await db.AgentUpdatePackages.SingleOrDefaultAsync(p => p.Id == packageId, cancellationToken);
            if (package is null)
            {
                return PackageDeleteOutcome.NotFound;
            }

            // A rollout still running will ask more agents for this package (10b-3).
            if (await db.AgentUpdates.AnyAsync(u => u.PackageId == packageId && InProgress.Contains(u.Status), cancellationToken)
                || await db.AgentUpdateRollouts.AnyAsync(r => r.PackageId == packageId && r.Status == AgentUpdateRolloutStatus.Running, cancellationToken))
            {
                return PackageDeleteOutcome.InUse;
            }

            db.AgentUpdatePackages.Remove(package);
            await db.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            db.ChangeTracker.Clear();
        }

        File.Delete(PackagePath(packageId));
        return PackageDeleteOutcome.Deleted;
    }

    public async Task<AgentUpdatePreparation> PrepareAsync(Guid agentId, Guid packageId, Guid userId, CancellationToken cancellationToken)
    {
        var agent = await db.Agents.AsNoTracking().SingleOrDefaultAsync(a => a.Id == agentId, cancellationToken);
        if (agent is null)
        {
            return AgentUpdatePreparation.Of(AgentUpdateOutcome.AgentNotFound);
        }

        if (agent.Status == AgentStatus.Revoked)
        {
            return AgentUpdatePreparation.Of(AgentUpdateOutcome.AgentRevoked);
        }

        var package = await db.AgentUpdatePackages.AsNoTracking().SingleOrDefaultAsync(p => p.Id == packageId, cancellationToken);
        if (package is null)
        {
            return AgentUpdatePreparation.Of(AgentUpdateOutcome.PackageNotFound);
        }

        if (!string.Equals(AgentUpdatePackage.RidOf(agent.Os, agent.Arch), package.Rid, StringComparison.Ordinal))
        {
            return AgentUpdatePreparation.Of(AgentUpdateOutcome.WrongPlatform);
        }

        await ExpireAsync(timeProvider.GetUtcNow() - options.Value.StaleAfter, cancellationToken);
        if (await db.AgentUpdates.AnyAsync(u => u.AgentId == agentId && InProgress.Contains(u.Status), cancellationToken))
        {
            return AgentUpdatePreparation.Of(AgentUpdateOutcome.InProgress);
        }

        var update = AgentUpdate.Request(
            Guid.CreateVersion7(timeProvider.GetUtcNow()), tenant.TenantId, agentId, package, agent.AgentVersion, userId, timeProvider.GetUtcNow());
        try
        {
            db.AgentUpdates.Add(update);
            await db.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            db.ChangeTracker.Clear();
        }

        return new AgentUpdatePreparation(
            AgentUpdateOutcome.Prepared,
            AgentUpdateDto.From(update),
            new UpdateAgentRequest(update.Id, package.Version, package.SizeBytes, package.Sha256, package.Signature));
    }

    public async Task MarkNotStartedAsync(Guid updateId, string reason, CancellationToken cancellationToken)
    {
        try
        {
            var update = await db.AgentUpdates.SingleOrDefaultAsync(u => u.Id == updateId, cancellationToken);
            if (update is not null && update.Apply(AgentUpdateStatus.Failed, reason, timeProvider.GetUtcNow()))
            {
                await db.SaveChangesAsync(cancellationToken);
            }
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    public async Task<AgentUpdateDto?> GetAsync(Guid updateId, CancellationToken cancellationToken) =>
        await db.AgentUpdates.AsNoTracking().SingleOrDefaultAsync(u => u.Id == updateId, cancellationToken) is { } update
            ? AgentUpdateDto.From(update)
            : null;

    public async Task<IReadOnlyList<AgentUpdateDto>> ListAsync(Guid? agentId, int limit, CancellationToken cancellationToken)
    {
        var query = db.AgentUpdates.AsNoTracking();
        if (agentId is { } agent)
        {
            query = query.Where(u => u.AgentId == agent);
        }

        var updates = await query.OrderByDescending(u => u.RequestedAt).ThenByDescending(u => u.Id)
            .Take(Math.Clamp(limit, 1, MaxListed)).ToListAsync(cancellationToken);
        return [.. updates.Select(AgentUpdateDto.From)];
    }

    public async Task<AgentUpdateEventOutcome> RecordEventAsync(Guid agentId, AgentUpdateEvent updateEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(updateEvent);
        AgentUpdate? ended = null;
        try
        {
            var update = await db.AgentUpdates.SingleOrDefaultAsync(u => u.Id == updateEvent.UpdateId && u.AgentId == agentId, cancellationToken);
            if (update is null)
            {
                return AgentUpdateEventOutcome.Refused;
            }

            var changed = update.Apply(updateEvent.Status, updateEvent.Reason, timeProvider.GetUtcNow());
            await db.SaveChangesAsync(cancellationToken);
            if (!changed)
            {
                return AgentUpdateEventOutcome.Unchanged;
            }

            if (update.IsFinished)
            {
                ended = update;
            }
        }
        finally
        {
            db.ChangeTracker.Clear();
        }

        if (ended is not null)
        {
            await AuditFinishedAsync(ended);
        }

        return AgentUpdateEventOutcome.Recorded;
    }

    public async Task ObserveVersionAsync(Guid agentId, string version, CancellationToken cancellationToken)
    {
        List<AgentUpdate> ended = [];
        try
        {
            var updates = await db.AgentUpdates.Where(u => u.AgentId == agentId && InProgress.Contains(u.Status)).ToListAsync(cancellationToken);
            var now = timeProvider.GetUtcNow();
            ended.AddRange(updates.Where(u => u.ObserveVersion(version, now)));
            if (ended.Count > 0)
            {
                await db.SaveChangesAsync(cancellationToken);
            }
        }
        finally
        {
            db.ChangeTracker.Clear();
        }

        foreach (var update in ended)
        {
            await AuditFinishedAsync(update);
        }
    }

    public async Task<Stream?> OpenPackageAsync(Guid agentId, Guid updateId, CancellationToken cancellationToken)
    {
        var update = await db.AgentUpdates.AsNoTracking()
            .SingleOrDefaultAsync(u => u.Id == updateId && u.AgentId == agentId, cancellationToken);
        if (update is null || update.Status is not (AgentUpdateStatus.Pending or AgentUpdateStatus.Downloading))
        {
            return null;
        }

        try
        {
            return new FileStream(PackagePath(update.PackageId), FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, useAsync: true);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    public async Task<int> ExpireAsync(DateTimeOffset silentSince, CancellationToken cancellationToken)
    {
        List<AgentUpdate> ended = [];
        try
        {
            var stale = await db.AgentUpdates.Where(u => InProgress.Contains(u.Status) && u.LastSeenAt < silentSince).ToListAsync(cancellationToken);
            var now = timeProvider.GetUtcNow();
            ended.AddRange(stale.Where(u => u.Expire(silentSince, now)));
            if (ended.Count > 0)
            {
                await db.SaveChangesAsync(cancellationToken);
            }
        }
        finally
        {
            db.ChangeTracker.Clear();
        }

        foreach (var update in ended)
        {
            await AuditFinishedAsync(update);
        }

        return ended.Count;
    }

    private static readonly AgentUpdateStatus[] InProgress = [AgentUpdateStatus.Pending, AgentUpdateStatus.Downloading, AgentUpdateStatus.Installing];

    private string PackagePath(Guid packageId) => Path.Combine(TenantDirectory, packageId.ToString("N"));

    private static void CreateOwnerOnlyDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
            return;
        }

        Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private Task AuditFinishedAsync(AgentUpdate update) =>
        audit.WriteAsync(
            new AuditEvent(AuditAction.AgentUpdateFinished, update.Status == AgentUpdateStatus.Succeeded)
            {
                AgentId = update.AgentId,
                Target = update.ToVersion,
                Details = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["updateId"] = update.Id.ToString(),
                    ["fromVersion"] = update.FromVersion,
                    ["toVersion"] = update.ToVersion,
                    ["status"] = update.Status.ToString(),
                    ["reason"] = update.Reason ?? string.Empty,
                },
            },
            CancellationToken.None);
}
