using System.Globalization;
using BackupHub.Application.Audit;
using BackupHub.Application.Databases;
using BackupHub.Application.Jobs;
using BackupHub.Application.Tenants;
using BackupHub.Domain.Agents;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Databases;
using BackupHub.Domain.Jobs;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BackupHub.Infrastructure.Databases;

/// <summary>The stored passwords of database instances: encrypted with the tenant's key (S5, S9, S19).</summary>
internal static class DatabasePasswords
{
    public const string Purpose = "database-password";
}

/// <summary>
/// Database instances of the tenant in scope (F01, S19: global query filter and save interceptor). An instance belongs
/// to an active agent of the tenant; one in a container names a container of the agent's last discovery (S10). Each
/// change is audited without the password and asks for a <c>SyncSchedule</c> to the agent.
/// </summary>
internal sealed class EfDatabaseInstances(
    BackupHubDbContext db,
    ITenantDataProtector protector,
    TimeProvider timeProvider,
    IAuditLog audit,
    IScheduleSync scheduleSync) : IDatabaseInstances
{
    public async Task<IReadOnlyList<DatabaseInstanceDto>> ListAsync(Guid? agentId, CancellationToken cancellationToken)
    {
        var query = db.DatabaseInstances.AsNoTracking();
        if (agentId is { } agent)
        {
            query = query.Where(i => i.AgentId == agent);
        }

        var instances = await query.OrderBy(i => i.Name).ThenBy(i => i.Id).ToListAsync(cancellationToken);
        return [.. instances.Select(DatabaseInstanceDto.From)];
    }

    public async Task<DatabaseInstanceDto?> GetAsync(Guid id, CancellationToken cancellationToken) =>
        await db.DatabaseInstances.AsNoTracking().SingleOrDefaultAsync(i => i.Id == id, cancellationToken) is { } instance
            ? DatabaseInstanceDto.From(instance)
            : null;

    public async Task<DatabaseInstanceResult> CreateAsync(Guid agentId, DatabaseInstanceInput input, Guid userId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (await CheckAgentAsync(agentId, cancellationToken) is { } refused)
        {
            return refused;
        }

        if (!DatabaseInstanceSettings.TryCreate(input with { RemovePassword = false }, hasStoredPassword: false, out var settings, out var errors))
        {
            return new DatabaseInstanceResult(DatabaseInstanceOutcome.Invalid, Errors: errors);
        }

        return await AddAsync(agentId, settings!, input.Password, userId, cancellationToken);
    }

    public async Task<DatabaseInstanceResult> CreateFromDiscoveryAsync(Guid agentId, string? containerId, string? name, Guid userId, CancellationToken cancellationToken)
    {
        if (await CheckAgentAsync(agentId, cancellationToken) is { } refused)
        {
            return refused;
        }

        var discovery = await db.DockerDiscoveries.AsNoTracking().SingleOrDefaultAsync(d => d.AgentId == agentId, cancellationToken);
        var container = discovery?.Containers.FirstOrDefault(c => string.Equals(c.ContainerId, containerId, StringComparison.Ordinal));
        if (container is null)
        {
            return DatabaseInstanceResult.Of(DatabaseInstanceOutcome.ContainerNotDiscovered);
        }

        if (!DatabaseNames.SupportedEngines.Contains(container.Engine))
        {
            return DatabaseInstanceResult.Of(DatabaseInstanceOutcome.EngineNotSupported);
        }

        var defaultName = container.Name.Length <= DatabaseInstanceSettings.NameMaxLength
            ? container.Name
            : container.Name[..DatabaseInstanceSettings.NameMaxLength];
        var input = new DatabaseInstanceInput(
            name ?? defaultName,
            DatabaseNames.EngineName(container.Engine),
            DatabaseNames.ModeName(DatabaseAccessMode.DockerContainer),
            ContainerId: container.ContainerId,
            ComposeProject: container.ComposeProject,
            Port: container.Port,
            CredentialsFromContainer: container.HasCredentials);
        if (!DatabaseInstanceSettings.TryCreate(input, hasStoredPassword: false, out var settings, out var errors))
        {
            return new DatabaseInstanceResult(DatabaseInstanceOutcome.Invalid, Errors: errors);
        }

        return await AddAsync(agentId, settings!, password: null, userId, cancellationToken);
    }

    public async Task<DatabaseInstanceResult> UpdateAsync(Guid id, DatabaseInstanceInput input, Guid userId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var instance = await db.DatabaseInstances.SingleOrDefaultAsync(i => i.Id == id, cancellationToken);
        if (instance is null)
        {
            return DatabaseInstanceResult.Of(DatabaseInstanceOutcome.NotFound);
        }

        if (!DatabaseInstanceSettings.TryCreate(input, instance.HasStoredPassword, out var settings, out var errors))
        {
            return new DatabaseInstanceResult(DatabaseInstanceOutcome.Invalid, Errors: errors);
        }

        if (await ContainerRefusalAsync(instance.AgentId, settings!, cancellationToken) is { } containerRefused)
        {
            return containerRefused;
        }

        if (await NameTakenAsync(instance.AgentId, settings!.Name, instance.Id, cancellationToken))
        {
            return DatabaseInstanceResult.Of(DatabaseInstanceOutcome.DuplicateName);
        }

        var hadPassword = instance.HasStoredPassword;
        var encrypted = input.Password is null ? null : protector.Protect(DatabasePasswords.Purpose, input.Password);
        instance.Update(settings, encrypted, input.RemovePassword, timeProvider.GetUtcNow());
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            return DatabaseInstanceResult.Of(DatabaseInstanceOutcome.DuplicateName);
        }

        var passwordChanged = input.Password is not null || hadPassword != instance.HasStoredPassword;
        await WriteAuditAsync(AuditAction.DatabaseInstanceUpdated, userId, instance, new Dictionary<string, string>
        {
            ["revision"] = instance.Revision.ToString(CultureInfo.InvariantCulture),
            ["passwordChanged"] = passwordChanged ? "true" : "false",
        });
        scheduleSync.Request(instance.TenantId, instance.AgentId);
        return new DatabaseInstanceResult(DatabaseInstanceOutcome.Done, DatabaseInstanceDto.From(instance));
    }

    public async Task<DatabaseInstanceResult> DeleteAsync(Guid id, Guid userId, CancellationToken cancellationToken)
    {
        var instance = await db.DatabaseInstances.SingleOrDefaultAsync(i => i.Id == id, cancellationToken);
        if (instance is null)
        {
            return DatabaseInstanceResult.Of(DatabaseInstanceOutcome.NotFound);
        }

        // The sources are a jsonb column read with the job: the agent's jobs are few, they are checked here.
        var jobs = await db.BackupJobs.AsNoTracking().Where(j => j.AgentId == instance.AgentId).ToListAsync(cancellationToken);
        var users = jobs.Where(j => j.Sources.OfType<DatabaseSource>().Any(s => s.InstanceId == instance.Id)).Select(j => j.Name).ToArray();
        if (users.Length > 0)
        {
            return new DatabaseInstanceResult(DatabaseInstanceOutcome.InUse, Errors: new Dictionary<string, string[]> { ["jobs"] = users });
        }

        db.DatabaseInstances.Remove(instance);
        await db.SaveChangesAsync(cancellationToken);
        await WriteAuditAsync(AuditAction.DatabaseInstanceDeleted, userId, instance, []);
        scheduleSync.Request(instance.TenantId, instance.AgentId);
        return DatabaseInstanceResult.Of(DatabaseInstanceOutcome.Done);
    }

    private async Task<DatabaseInstanceResult> AddAsync(Guid agentId, DatabaseInstanceSettings settings, string? password, Guid userId, CancellationToken cancellationToken)
    {
        if (await ContainerRefusalAsync(agentId, settings, cancellationToken) is { } containerRefused)
        {
            return containerRefused;
        }

        if (await NameTakenAsync(agentId, settings.Name, null, cancellationToken))
        {
            return DatabaseInstanceResult.Of(DatabaseInstanceOutcome.DuplicateName);
        }

        var now = timeProvider.GetUtcNow();
        var encrypted = password is null ? null : protector.Protect(DatabasePasswords.Purpose, password);
        var instance = DatabaseInstance.Create(Guid.CreateVersion7(now), agentId, settings, encrypted, now);
        db.DatabaseInstances.Add(instance);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            return DatabaseInstanceResult.Of(DatabaseInstanceOutcome.DuplicateName);
        }

        await WriteAuditAsync(AuditAction.DatabaseInstanceCreated, userId, instance, new Dictionary<string, string>
        {
            ["engine"] = DatabaseNames.EngineName(instance.Engine),
            ["mode"] = DatabaseNames.ModeName(instance.Mode),
            ["passwordStored"] = instance.HasStoredPassword ? "true" : "false",
        });
        scheduleSync.Request(instance.TenantId, instance.AgentId);
        return new DatabaseInstanceResult(DatabaseInstanceOutcome.Done, DatabaseInstanceDto.From(instance));
    }

    private async Task<DatabaseInstanceResult?> CheckAgentAsync(Guid agentId, CancellationToken cancellationToken)
    {
        var status = await db.Agents.AsNoTracking().Where(a => a.Id == agentId).Select(a => (AgentStatus?)a.Status).SingleOrDefaultAsync(cancellationToken);
        return status switch
        {
            null => DatabaseInstanceResult.Of(DatabaseInstanceOutcome.AgentNotFound),
            AgentStatus.Active => null,
            _ => DatabaseInstanceResult.Of(DatabaseInstanceOutcome.AgentRevoked),
        };
    }

    /// <summary>A container must be in the agent's last discovery, with the same engine (S10; the agent checks its own registry again).</summary>
    private async Task<DatabaseInstanceResult?> ContainerRefusalAsync(Guid agentId, DatabaseInstanceSettings settings, CancellationToken cancellationToken)
    {
        if (settings.Mode != DatabaseAccessMode.DockerContainer)
        {
            return null;
        }

        var discovery = await db.DockerDiscoveries.AsNoTracking().SingleOrDefaultAsync(d => d.AgentId == agentId, cancellationToken);
        var container = discovery?.Containers.FirstOrDefault(c => string.Equals(c.ContainerId, settings.ContainerId, StringComparison.Ordinal));
        if (container is null)
        {
            return DatabaseInstanceResult.Of(DatabaseInstanceOutcome.ContainerNotDiscovered);
        }

        return container.Engine == settings.Engine
            ? null
            : new DatabaseInstanceResult(DatabaseInstanceOutcome.Invalid, Errors: new Dictionary<string, string[]>
            {
                ["engine"] = [$"The container runs {DatabaseNames.EngineName(container.Engine)}."],
            });
    }

    private Task<bool> NameTakenAsync(Guid agentId, string name, Guid? exceptId, CancellationToken cancellationToken)
    {
        var lowered = name.ToLowerInvariant();
#pragma warning disable CA1862 // Translated to lower(...) in SQL: StringComparison cannot be translated.
        return db.DatabaseInstances.AnyAsync(i => i.AgentId == agentId && i.Id != exceptId && i.Name.ToLower() == lowered, cancellationToken);
#pragma warning restore CA1862
    }

    private Task WriteAuditAsync(AuditAction action, Guid userId, DatabaseInstance instance, Dictionary<string, string> details)
    {
        details["instanceId"] = instance.Id.ToString();
        return audit.WriteAsync(
            new AuditEvent(action, true) { UserId = userId, AgentId = instance.AgentId, Target = instance.Name, Details = details },
            CancellationToken.None);
    }
}
