using System.Text.Json;
using BackupHub.Application.Configuration;
using BackupHub.Application.Destinations;
using BackupHub.Application.Jobs;
using BackupHub.Application.Tenants;
using BackupHub.Domain.Agents;
using BackupHub.Domain.Alerts;
using BackupHub.Domain.Branding;
using BackupHub.Domain.Databases;
using BackupHub.Domain.Destinations;
using BackupHub.Domain.Jobs;
using BackupHub.Domain.Maintenance;
using BackupHub.Domain.Notifications;
using BackupHub.Infrastructure.Alerts;
using BackupHub.Infrastructure.Branding;
using BackupHub.Infrastructure.Databases;
using BackupHub.Infrastructure.Destinations;
using BackupHub.Infrastructure.Jobs;
using BackupHub.Infrastructure.Notifications;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace BackupHub.Infrastructure.Configuration;

/// <summary>
/// Applies an import plan to the tenant in scope, inside the caller's transaction (F45). Each entry is validated by the
/// rules of its own API (domain checks, agent roots and hooks, discovered containers, limits, unique names) and saved
/// on its own: an entry refused becomes a conflict, its changes are dropped, and the others go on, so that a preview
/// lists every conflict at once. Deletions (replace) run first, from the most dependent kind; then additions and
/// changes, from the least dependent. The caller commits only when no conflict is left.
/// </summary>
internal sealed class ConfigurationApplier(
    BackupHubDbContext db,
    ITenantDataProtector protector,
    ITenantContext tenant,
    ICronSchedule cron,
    NotificationRenderer renderer,
    IOptions<BrandingOptions> brandingOptions,
    TimeProvider timeProvider)
{
    /// <summary>Passes the validation of a channel imported without its secrets; never stored.</summary>
    private static readonly ChannelSecrets Placeholder = new("https://placeholder.invalid/", "123456789:" + new string('A', 32));

    private BackupHubDbContext Db { get; } = db;

    private ITenantDataProtector Protector { get; } = protector;

    private ITenantContext Tenant { get; } = tenant;

    private ICronSchedule Cron { get; } = cron;

    private NotificationRenderer Renderer { get; } = renderer;

    private IOptions<BrandingOptions> BrandingOptions { get; } = brandingOptions;

    /// <param name="Items">The plan's entries, those refused turned into conflicts.</param>
    /// <param name="Agents">The agents whose schedule changed: a <c>SyncSchedule</c> is due once committed.</param>
    public sealed record Result(IReadOnlyList<ImportItem> Items, IReadOnlySet<Guid> Agents, bool BrandChanged);

    public async Task<Result> ApplyAsync(ConfigurationPayload source, ImportPlan plan, ImportMode mode, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(plan);
        var run = new Run(this, source, plan, mode, timeProvider.GetUtcNow());
        await run.ExecuteAsync(cancellationToken);
        return new Result(run.Items, run.Agents, run.BrandChanged);
    }

    private sealed record Refusal(string Reason, IReadOnlyList<string> Fields)
    {
        public static Refusal Of(string reason, params string[] fields) => new(reason, fields);

        public static Refusal Invalid(IEnumerable<string> fields) => new("invalid", [.. fields.Order(StringComparer.Ordinal)]);
    }

    private sealed class Run(ConfigurationApplier owner, ConfigurationPayload source, ImportPlan plan, ImportMode mode, DateTimeOffset now)
    {
        private readonly BackupHubDbContext _db = owner.Db;
        private readonly Dictionary<Guid, Guid> _ids = new(plan.Ids);
        private readonly HashSet<Guid> _resolvedAgents = [.. plan.Agents.Where(a => a.TargetId is not null).Select(a => a.SourceId)];

        public List<ImportItem> Items { get; } = [.. plan.Items];

        public HashSet<Guid> Agents { get; } = [];

        public bool BrandChanged { get; private set; }

        private Guid Map(Guid id) => _ids.TryGetValue(id, out var mapped) ? mapped : id;

        private Guid NewId() => Guid.CreateVersion7(now);

        public async Task ExecuteAsync(CancellationToken ct)
        {
            if (mode == ImportMode.Replace)
            {
                await EachAsync(ImportKinds.Rule, ImportAction.Delete, DeleteRuleAsync, ct);
                await EachAsync(ImportKinds.Job, ImportAction.Delete, DeleteJobAsync, ct);
                await EachAsync(ImportKinds.DatabaseInstance, ImportAction.Delete, DeleteInstanceAsync, ct);
                await EachAsync(ImportKinds.Channel, ImportAction.Delete, DeleteChannelAsync, ct);
                await EachAsync(ImportKinds.JobTemplate, ImportAction.Delete, DeleteTemplateAsync, ct);
                await EachAsync(ImportKinds.Label, ImportAction.Delete, DeleteLabelAsync, ct);
                await EachAsync(ImportKinds.Destination, ImportAction.Delete, DeleteDestinationAsync, ct);
                await EachAsync(ImportKinds.MessageTemplate, ImportAction.Delete, DeleteMessageTemplateAsync, ct);
                await EachAsync(ImportKinds.BrandAsset, ImportAction.Delete, DeleteAssetAsync, ct);
                await EachAsync(ImportKinds.NotificationSettings, ImportAction.Delete, _ => DeleteSingletonAsync(_db.NotificationSettings, ct), ct);
                await EachAsync(ImportKinds.Email, ImportAction.Delete, _ => DeleteSingletonAsync(_db.EmailSettings, ct), ct);
                await EachAsync(ImportKinds.AlertThresholds, ImportAction.Delete, _ => DeleteSingletonAsync(_db.AlertThresholds, ct), ct);
            }

            await AddOrUpdateAsync(ImportKinds.Label, SaveLabelAsync, ct);
            await AddOrUpdateAsync(ImportKinds.Destination, SaveDestinationAsync, ct);
            await AddOrUpdateAsync(ImportKinds.Repository, SaveRepositoryAsync, ct);
            await AddOrUpdateAsync(ImportKinds.DatabaseInstance, SaveInstanceAsync, ct);
            await AddOrUpdateAsync(ImportKinds.Job, SaveJobAsync, ct);
            await AddOrUpdateAsync(ImportKinds.JobTemplate, SaveTemplateAsync, ct);
            await AddOrUpdateAsync(ImportKinds.Channel, SaveChannelAsync, ct);
            await AddOrUpdateAsync(ImportKinds.Rule, SaveRuleAsync, ct);
            await AddOrUpdateAsync(ImportKinds.MessageTemplate, SaveMessageTemplateAsync, ct);
            await AddOrUpdateAsync(ImportKinds.NotificationSettings, SaveNotificationSettingsAsync, ct);
            await AddOrUpdateAsync(ImportKinds.Email, SaveEmailAsync, ct);
            await AddOrUpdateAsync(ImportKinds.AlertThresholds, SaveThresholdsAsync, ct);
            await AddOrUpdateAsync(ImportKinds.Brand, SaveBrandAsync, ct);
            await AddOrUpdateAsync(ImportKinds.BrandAsset, SaveAssetAsync, ct);
        }

        private Task AddOrUpdateAsync(string kind, Func<ImportItem, CancellationToken, Task<Refusal?>> apply, CancellationToken ct) =>
            EachAsync(kind, null, item => apply(item, ct), ct);

        /// <summary>
        /// Applies the entries of a kind and action (null: add and update) one by one. An entry refused, or whose save
        /// fails (a unique index), becomes a conflict and its changes are dropped; EF Core rolls the failed save back to
        /// its savepoint, so the transaction goes on.
        /// </summary>
        private async Task EachAsync(string kind, ImportAction? action, Func<ImportItem, Task<Refusal?>> apply, CancellationToken ct)
        {
            for (var index = 0; index < Items.Count; index++)
            {
                var item = Items[index];
                var wanted = action is { } only ? item.Action == only : item.Action is ImportAction.Add or ImportAction.Update;
                if (item.Kind != kind || !wanted)
                {
                    continue;
                }

                Refusal? refusal;
                try
                {
                    refusal = await apply(item);
                    if (refusal is null)
                    {
                        await _db.SaveChangesAsync(ct);
                    }
                }
                catch (DbUpdateException)
                {
                    refusal = Refusal.Of("save_failed");
                }
                catch (ArgumentException exception)
                {
                    refusal = Refusal.Of("invalid", exception.ParamName ?? string.Empty);
                }

                if (refusal is not null)
                {
                    _db.ChangeTracker.Clear();
                    if (item.SourceId is { } sourceId && item.Action == ImportAction.Add)
                    {
                        _ids.Remove(sourceId);
                    }

                    Items[index] = item with { Action = ImportAction.Conflict, Fields = refusal.Fields, Reason = refusal.Reason };
                }
            }
        }

        // Labels -------------------------------------------------------------------------------------------------

        private async Task<Refusal?> SaveLabelAsync(ImportItem item, CancellationToken ct)
        {
            var label = source.Labels.First(l => l.Id == item.SourceId);
            var kind = label.Kind switch
            {
                "group" => AgentLabelKind.Group,
                "tag" => AgentLabelKind.Tag,
                _ => (AgentLabelKind?)null,
            };
            if (kind is null)
            {
                return Refusal.Invalid(["kind"]);
            }

            if (!AgentLabel.TryNormalizeName(label.Name, out var name, out _) || !AgentLabel.TryNormalizeColor(label.Color, out var color, out _))
            {
                return Refusal.Invalid(["name", "color"]);
            }

            var wanted = label.AgentIds.Where(_resolvedAgents.Contains).Select(Map).ToHashSet();
            if (item.Action == ImportAction.Add)
            {
                if (await _db.AgentLabels.CountAsync(l => l.Kind == kind, ct) >= AgentLabel.MaxPerKind)
                {
                    return Refusal.Of("limit_reached");
                }

                var created = AgentLabel.Create(NewId(), kind.Value, name, color, now);
                _db.AgentLabels.Add(created);
                _ids[label.Id] = created.Id;
                foreach (var agent in wanted)
                {
                    _db.AgentLabelAssignments.Add(AgentLabelAssignment.Create(agent, created.Id));
                }

                return null;
            }

            var existing = await _db.AgentLabels.SingleAsync(l => l.Id == item.TargetId, ct);
            existing.Update(name, color);
            var current = await _db.AgentLabelAssignments.Where(a => a.LabelId == existing.Id).ToListAsync(ct);
            if (mode == ImportMode.Replace)
            {
                _db.AgentLabelAssignments.RemoveRange(current.Where(a => !wanted.Contains(a.AgentId)));
            }

            foreach (var agent in wanted.Where(a => current.All(c => c.AgentId != a)))
            {
                _db.AgentLabelAssignments.Add(AgentLabelAssignment.Create(agent, existing.Id));
            }

            return null;
        }

        private async Task<Refusal?> DeleteLabelAsync(ImportItem item)
        {
            _db.AgentLabels.Remove(await _db.AgentLabels.SingleAsync(l => l.Id == item.TargetId));
            return null;
        }

        // Destinations -------------------------------------------------------------------------------------------

        private async Task<Refusal?> SaveDestinationAsync(ImportItem item, CancellationToken ct)
        {
            var destination = source.Destinations.First(d => d.Id == item.SourceId);
            if (!Destination.TryNormalizeName(destination.Name, out var name, out _))
            {
                return Refusal.Invalid(["name"]);
            }

            if (!Destination.TryNormalizeRootFolder(destination.RootFolder, out var folder, out _))
            {
                return Refusal.Invalid(["rootFolder"]);
            }

            var lowered = name.ToLowerInvariant();
            var exceptId = item.TargetId ?? Guid.Empty;
#pragma warning disable CA1862 // Translated to lower(...) in SQL: StringComparison cannot be translated.
            if (await _db.Destinations.AnyAsync(d => d.Id != exceptId && d.Name.ToLower() == lowered, ct))
#pragma warning restore CA1862
            {
                return Refusal.Of("name_taken", "name");
            }

            string? encrypted = null;
            if (destination.Secrets is { } secrets && (item.Action == ImportAction.Add || item.Fields.Contains(ImportKinds.SecretField)))
            {
                if (!Destination.TryNormalizeClientCredential(secrets.ClientId, "client id", out var clientId, out _)
                    || !Destination.TryNormalizeClientCredential(secrets.ClientSecret, "client secret", out var clientSecret, out _)
                    || string.IsNullOrWhiteSpace(secrets.Scope) || secrets.Scope.Length > 256
                    || !IsTokenObject(secrets.TokenJson))
                {
                    return Refusal.Invalid([ImportKinds.SecretField]);
                }

                encrypted = DestinationConfigCodec.Protect(owner.Protector, new DestinationConfig(clientId, clientSecret, secrets.Scope.Trim(), secrets.TokenJson));
            }

            if (item.Action == ImportAction.Add)
            {
                if (encrypted is null)
                {
                    return Refusal.Of(ImportReasons.SecretMissing);
                }

                var created = Destination.Create(NewId(), name, folder, encrypted, now);
                created.SetConfiguration(encrypted, destination.Secrets!.TokenJson is not null, now);
                _db.Destinations.Add(created);
                _ids[destination.Id] = created.Id;
                return null;
            }

            var existing = await _db.Destinations.SingleAsync(d => d.Id == item.TargetId, ct);
            if (!string.Equals(existing.RootFolder, folder, StringComparison.Ordinal) && await _db.Repositories.AnyAsync(r => r.DestinationId == existing.Id, ct))
            {
                return Refusal.Of("root_folder_locked", "rootFolder");
            }

            existing.Update(name, folder, now);
            if (encrypted is not null)
            {
                existing.SetConfiguration(encrypted, destination.Secrets!.TokenJson is not null, now);
            }

            return null;
        }

        private async Task<Refusal?> DeleteDestinationAsync(ImportItem item)
        {
            var id = item.TargetId!.Value;
            if (await _db.BackupJobs.AnyAsync(j => j.DestinationId == id) || await _db.Repositories.AnyAsync(r => r.DestinationId == id))
            {
                return Refusal.Of("destination_in_use");
            }

            _db.Destinations.Remove(await _db.Destinations.SingleAsync(d => d.Id == id));
            return null;
        }

        // Repositories -------------------------------------------------------------------------------------------

        private async Task<Refusal?> SaveRepositoryAsync(ImportItem item, CancellationToken ct)
        {
            var repository = source.Repositories.First(r => r.Id == item.SourceId);
            var integrity = repository.Integrity;
            if (!IntegritySettings.TryValidate(integrity.IntervalDays, integrity.SubsetPercent, out var errors))
            {
                return Refusal.Invalid(errors.Keys);
            }

            var settings = new IntegritySettings(integrity.Enabled, integrity.IntervalDays, integrity.SubsetPercent, integrity.FullMonthly);
            if (item.Action == ImportAction.Update)
            {
                (await _db.Repositories.SingleAsync(r => r.Id == item.TargetId, ct)).ConfigureIntegrity(settings);
                return null;
            }

            var agentId = Map(repository.AgentId);
            var destinationId = Map(repository.DestinationId);
            var destination = await _db.Destinations.AsNoTracking().SingleOrDefaultAsync(d => d.Id == destinationId, ct);
            if (destination is null)
            {
                return Refusal.Of(ImportReasons.DestinationMissing);
            }

            if (repository.Password is not { Length: > 0 and <= 256 } password || password.Any(char.IsControl))
            {
                return Refusal.Invalid([ImportKinds.SecretField]);
            }

            if (!Repository.IsImportablePath(destination.RootFolder, repository.Path))
            {
                return Refusal.Of("repository_path_invalid", "path");
            }

            if (await _db.Repositories.AnyAsync(r => r.AgentId == agentId && r.DestinationId == destinationId, ct))
            {
                return Refusal.Of("repository_exists");
            }

            var created = Repository.Import(
                NewId(),
                agentId,
                destinationId,
                destination.RootFolder,
                repository.Path,
                owner.Protector.Protect(RepositoryPasswords.Purpose, password),
                repository.InitializedAt,
                now);
            created.ConfigureIntegrity(settings);
            _db.Repositories.Add(created);
            _ids[repository.Id] = created.Id;
            return null;
        }

        // Database instances -------------------------------------------------------------------------------------

        private async Task<Refusal?> SaveInstanceAsync(ImportItem item, CancellationToken ct)
        {
            var instance = source.DatabaseInstances.First(i => i.Id == item.SourceId);
            var password = source.IncludesSecrets ? instance.Password : null;
            var removePassword = source.IncludesSecrets && !instance.HasPassword;
            var existing = item.Action == ImportAction.Update ? await _db.DatabaseInstances.SingleAsync(i => i.Id == item.TargetId, ct) : null;
            var input = instance.Settings with { Password = password, RemovePassword = removePassword && existing is not null };
            if (!DatabaseInstanceSettings.TryCreate(input, existing?.HasStoredPassword ?? false, out var settings, out var errors))
            {
                return Refusal.Invalid(errors.Keys);
            }

            var agentId = existing?.AgentId ?? Map(instance.AgentId);
            if (settings!.Mode == DatabaseAccessMode.DockerContainer)
            {
                var discovery = await _db.DockerDiscoveries.AsNoTracking().SingleOrDefaultAsync(d => d.AgentId == agentId, ct);
                var container = discovery?.Containers.FirstOrDefault(c => string.Equals(c.ContainerId, settings.ContainerId, StringComparison.Ordinal));
                if (container is null || container.Engine != settings.Engine)
                {
                    return Refusal.Of("container_not_discovered", "containerId");
                }
            }

            var lowered = settings.Name.ToLowerInvariant();
            var exceptId = existing?.Id ?? Guid.Empty;
#pragma warning disable CA1862 // Translated to lower(...) in SQL: StringComparison cannot be translated.
            if (await _db.DatabaseInstances.AnyAsync(i => i.AgentId == agentId && i.Id != exceptId && i.Name.ToLower() == lowered, ct))
#pragma warning restore CA1862
            {
                return Refusal.Of("name_taken", "name");
            }

            var encrypted = password is null ? null : owner.Protector.Protect(DatabasePasswords.Purpose, password);
            if (existing is null)
            {
                var created = DatabaseInstance.Create(NewId(), agentId, settings, encrypted, now);
                _db.DatabaseInstances.Add(created);
                _ids[instance.Id] = created.Id;
            }
            else
            {
                existing.Update(settings, encrypted, removePassword, now);
            }

            Agents.Add(agentId);
            return null;
        }

        private async Task<Refusal?> DeleteInstanceAsync(ImportItem item)
        {
            var instance = await _db.DatabaseInstances.SingleAsync(i => i.Id == item.TargetId);
            var jobs = await _db.BackupJobs.AsNoTracking().Where(j => j.AgentId == instance.AgentId).ToListAsync();
            if (jobs.Any(j => j.Sources.OfType<DatabaseSource>().Any(s => s.InstanceId == instance.Id)))
            {
                return Refusal.Of("instance_in_use");
            }

            _db.DatabaseInstances.Remove(instance);
            Agents.Add(instance.AgentId);
            return null;
        }

        // Jobs ---------------------------------------------------------------------------------------------------

        private async Task<Refusal?> SaveJobAsync(ImportItem item, CancellationToken ct)
        {
            var job = source.Jobs.First(j => j.Id == item.SourceId);
            var existing = item.Action == ImportAction.Update ? await _db.BackupJobs.SingleAsync(j => j.Id == item.TargetId, ct) : null;
            var agentId = existing?.AgentId ?? Map(job.AgentId);
            var destinationId = existing?.DestinationId ?? Map(job.DestinationId);
            var agent = await _db.Agents.AsNoTracking().SingleOrDefaultAsync(a => a.Id == agentId && a.Status == AgentStatus.Active, ct);
            if (agent is null)
            {
                return Refusal.Of(ImportReasons.AgentUnresolved);
            }

            if (!await _db.Repositories.AnyAsync(r => r.AgentId == agentId && r.DestinationId == destinationId, ct))
            {
                return Refusal.Of(ImportReasons.RepositoryMissing);
            }

            var validation = EfBackupJobs.Validate(agent, ImportPlanner.RemapJob(job.Settings, Map), owner.Cron);
            var refusal = validation.Refusal
                ?? await EfBackupJobs.UnknownInstancesAsync(_db, agentId, validation.Settings!, ct)
                ?? await EfBackupJobs.UnknownProjectsAsync(_db, agent, validation.Settings!, ct);
            if (refusal is not null)
            {
                return new Refusal(JobReason(refusal.Outcome), [.. (refusal.Errors?.Keys ?? []).Order(StringComparer.Ordinal)]);
            }

            var settings = validation.Settings!;
            var lowered = settings.Name.ToLowerInvariant();
            var exceptId = existing?.Id ?? Guid.Empty;
#pragma warning disable CA1862 // Translated to lower(...) in SQL: StringComparison cannot be translated.
            if (await _db.BackupJobs.AnyAsync(j => j.AgentId == agentId && j.Id != exceptId && j.Name.ToLower() == lowered, ct))
#pragma warning restore CA1862
            {
                return Refusal.Of("name_taken", "name");
            }

            var restoreTest = job.RestoreTest;
            if (!RestoreTestSettings.TryValidate(restoreTest.IntervalDays, restoreTest.SampleSize, out var errors))
            {
                return Refusal.Invalid(errors.Keys);
            }

            if (existing is null)
            {
                existing = BackupJob.Create(NewId(), agentId, destinationId, settings, now);
                _db.BackupJobs.Add(existing);
                _ids[job.Id] = existing.Id;
            }
            else
            {
                existing.Update(settings, now);
            }

            existing.ConfigureRestoreTest(new RestoreTestSettings(restoreTest.Enabled, restoreTest.IntervalDays, restoreTest.SampleSize));
            await JobAlertRules.StageAsync(_db, existing.Id, settings.Alerts, now, ct);
            Agents.Add(agentId);
            return null;
        }

        private async Task<Refusal?> DeleteJobAsync(ImportItem item)
        {
            var job = await _db.BackupJobs.SingleAsync(j => j.Id == item.TargetId);
            _db.BackupJobs.Remove(job);
            Agents.Add(job.AgentId);
            return null;
        }

        private static string JobReason(JobOutcome outcome) => outcome switch
        {
            JobOutcome.DuplicateName => "name_taken",
            JobOutcome.SourceOutsideRoots => "source_outside_roots",
            JobOutcome.HookUnknown => "hook_unknown",
            JobOutcome.DatabaseInstanceUnknown => "database_instance_unknown",
            JobOutcome.ComposeProjectUnknown => "compose_project_unknown",
            _ => "invalid",
        };

        // Job templates ------------------------------------------------------------------------------------------

        private async Task<Refusal?> SaveTemplateAsync(ImportItem item, CancellationToken ct)
        {
            var template = source.JobTemplates.First(t => t.Id == item.SourceId);
            if (!JobTemplate.TryValidate(template.Settings, out var valid, out var errors))
            {
                return Refusal.Invalid(errors.Keys);
            }

            var lowered = valid!.Name.ToLowerInvariant();
            var exceptId = item.TargetId ?? Guid.Empty;
#pragma warning disable CA1862 // Translated to lower(...) in SQL: StringComparison cannot be translated.
            if (await _db.JobTemplates.AnyAsync(t => t.Id != exceptId && t.Name.ToLower() == lowered, ct))
#pragma warning restore CA1862
            {
                return Refusal.Of("name_taken", "name");
            }

            if (item.Action == ImportAction.Update)
            {
                (await _db.JobTemplates.SingleAsync(t => t.Id == item.TargetId, ct)).Apply(valid, now);
                return null;
            }

            if (await _db.JobTemplates.CountAsync(ct) >= JobTemplate.MaxPerTenant)
            {
                return Refusal.Of("limit_reached");
            }

            var created = JobTemplate.Create(NewId(), valid, now);
            _db.JobTemplates.Add(created);
            _ids[template.Id] = created.Id;
            return null;
        }

        private async Task<Refusal?> DeleteTemplateAsync(ImportItem item)
        {
            _db.JobTemplates.Remove(await _db.JobTemplates.SingleAsync(t => t.Id == item.TargetId));
            return null;
        }

        // Channels -----------------------------------------------------------------------------------------------

        private async Task<Refusal?> SaveChannelAsync(ImportItem item, CancellationToken ct)
        {
            var channel = source.Channels.First(c => c.Id == item.SourceId);
            if (!NotificationChannel.TryParseType(channel.Type, out var type) || (channel.IsDefault && type != ChannelType.Email))
            {
                return Refusal.Invalid(["type"]);
            }

            // An imported job may already have created the default channel (its alerts go there): it is then updated.
            var existing = item.Action == ImportAction.Update
                ? await _db.NotificationChannels.SingleAsync(c => c.Id == item.TargetId, ct)
                : channel.IsDefault ? await _db.NotificationChannels.SingleOrDefaultAsync(c => c.IsDefault, ct) : null;
            var secrets = channel.Secrets;
            var input = new NotificationChannelInput(
                channel.Type,
                channel.Name,
                channel.Enabled,
                [.. channel.Recipients],
                channel.ChatId,
                secrets?.Url,
                secrets?.Token,
                secrets is not null && secrets.Token is null);
            var withoutSecrets = secrets is null && type != ChannelType.Email;

            // Without its secrets, a new channel is checked against stand-in values, then kept disabled and incomplete.
            var current = existing is not null ? ReadSecrets(existing) : withoutSecrets ? Placeholder : null;
            if (!NotificationChannel.TryValidate(type, input, current, out var name, out var settings, out var valid, out var errors))
            {
                return Refusal.Invalid(errors.Keys);
            }

            if (existing is not null)
            {
                existing.Update(name, channel.Enabled, settings, ProtectSecrets(valid), NotificationChannel.HostOf(valid.Url), valid.Token is not null, now);
                _ids[channel.Id] = existing.Id;
                return null;
            }

            NotificationChannel created;
            if (channel.IsDefault)
            {
                created = NotificationChannel.CreateDefaultEmail(NewId(), name, now);
                created.Update(name, channel.Enabled, settings, null, null, false, now);
            }
            else if (withoutSecrets)
            {
                created = NotificationChannel.Create(NewId(), type, name, enabled: false, settings, null, NotificationChannel.HostOf("https://" + channel.UrlHost + "/"), false, now);
            }
            else
            {
                created = NotificationChannel.Create(NewId(), type, name, channel.Enabled, settings, ProtectSecrets(valid), NotificationChannel.HostOf(valid.Url), valid.Token is not null, now);
            }

            _db.NotificationChannels.Add(created);
            _ids[channel.Id] = created.Id;
            return null;
        }

        private async Task<Refusal?> DeleteChannelAsync(ImportItem item)
        {
            var id = item.TargetId!.Value;
            var channel = await _db.NotificationChannels.SingleAsync(c => c.Id == id);
            if (channel.IsDefault || await _db.NotificationRules.AnyAsync(r => r.ChannelId == id))
            {
                return Refusal.Of("channel_in_use");
            }

            _db.NotificationChannels.Remove(channel);
            return null;
        }

        private ChannelSecrets ReadSecrets(NotificationChannel channel) =>
            channel.ProtectedSecrets is null
                ? ChannelSecrets.Empty
                : JsonSerializer.Deserialize<ChannelSecrets>(owner.Protector.Unprotect(ChannelSender.SecretsPurpose, channel.ProtectedSecrets), JsonSerializerOptions.Web) ?? ChannelSecrets.Empty;

        private string? ProtectSecrets(ChannelSecrets secrets) =>
            secrets.Url is null && secrets.Token is null
                ? null
                : owner.Protector.Protect(ChannelSender.SecretsPurpose, JsonSerializer.Serialize(secrets, JsonSerializerOptions.Web));

        // Rules --------------------------------------------------------------------------------------------------

        private async Task<Refusal?> SaveRuleAsync(ImportItem item, CancellationToken ct)
        {
            var exported = source.Rules.First(r => r.Id == item.SourceId);
            var input = ImportPlanner.RemapRule(exported.Settings, Map);
            var channel = input.ChannelId is { } channelId
                ? await _db.NotificationChannels.AsNoTracking().SingleOrDefaultAsync(c => c.Id == channelId, ct)
                : null;
            if (!NotificationRule.TryValidate(input, channel?.Type ?? ChannelType.Webhook, out var rule, out var errors))
            {
                return Refusal.Invalid(errors.Keys);
            }

            if (channel is null)
            {
                return Refusal.Of(ImportReasons.ChannelSkipped, "channelId");
            }

            var agents = rule.Filter.AgentIds.ToList();
            var groups = rule.Filter.GroupIds.ToList();
            var jobs = rule.Filter.JobIds.ToList();
            if ((agents.Count > 0 && await _db.Agents.CountAsync(a => agents.Contains(a.Id), ct) != agents.Count)
                || (groups.Count > 0 && await _db.AgentLabels.CountAsync(l => groups.Contains(l.Id) && l.Kind == AgentLabelKind.Group, ct) != groups.Count)
                || (jobs.Count > 0 && await _db.BackupJobs.CountAsync(j => jobs.Contains(j.Id), ct) != jobs.Count))
            {
                return Refusal.Of(ImportReasons.FilterUnresolved, "filter");
            }

            if (item.Action == ImportAction.Update)
            {
                (await _db.NotificationRules.SingleAsync(r => r.Id == item.TargetId, ct)).Apply(rule, now);
                return null;
            }

            var created = NotificationRule.Create(NewId(), rule, null, now);
            _db.NotificationRules.Add(created);
            _ids[exported.Id] = created.Id;
            return null;
        }

        private async Task<Refusal?> DeleteRuleAsync(ImportItem item)
        {
            _db.NotificationRules.Remove(await _db.NotificationRules.SingleAsync(r => r.Id == item.TargetId));
            return null;
        }

        // Message templates --------------------------------------------------------------------------------------

        private async Task<Refusal?> SaveMessageTemplateAsync(ImportItem item, CancellationToken ct)
        {
            var template = source.MessageTemplates.First(t => string.Equals($"{t.Event}/{t.Locale}/{t.Kind}", item.Key, StringComparison.Ordinal));
            if (!NotificationEvents.TryParse(template.Event, out var notificationEvent)
                || !MessageTemplate.IsLocale(template.Locale)
                || !MessageTemplate.TryParseKind(template.Kind, out var kind))
            {
                return Refusal.Invalid(["key"]);
            }

            if (!MessageTemplate.TryValidate(kind, template.Content, out var valid, out var errors))
            {
                return Refusal.Invalid(errors.Keys);
            }

            var (_, renderErrors) = await owner.Renderer.PreviewAsync(notificationEvent, template.Locale, kind, valid!, ct);
            if (renderErrors is not null)
            {
                return Refusal.Invalid(renderErrors.Keys);
            }

            var existing = await FindTemplateAsync(item.Key, ct);
            if (existing is null)
            {
                _db.MessageTemplates.Add(MessageTemplate.Create(NewId(), notificationEvent, template.Locale, kind, valid!, now));
            }
            else
            {
                existing.Apply(valid!, now);
            }

            return null;
        }

        private async Task<Refusal?> DeleteMessageTemplateAsync(ImportItem item)
        {
            if (await FindTemplateAsync(item.Key, CancellationToken.None) is { } existing)
            {
                _db.MessageTemplates.Remove(existing);
            }

            return null;
        }

        private async Task<MessageTemplate?> FindTemplateAsync(string key, CancellationToken ct)
        {
            var parts = key.Split('/');
            if (parts.Length != 3 || !NotificationEvents.TryParse(parts[0], out var notificationEvent) || !MessageTemplate.TryParseKind(parts[2], out var kind))
            {
                return null;
            }

            var locale = parts[1];
            return await _db.MessageTemplates.SingleOrDefaultAsync(t => t.Event == notificationEvent && t.Locale == locale && t.Kind == kind, ct);
        }

        // Settings -----------------------------------------------------------------------------------------------

        private async Task<Refusal?> SaveNotificationSettingsAsync(ImportItem item, CancellationToken ct)
        {
            if (!NotificationSettings.TryValidate(source.NotificationSettings!, out var valid, out var errors))
            {
                return Refusal.Invalid(errors.Keys);
            }

            var settings = await _db.NotificationSettings.SingleOrDefaultAsync(ct);
            if (settings is null)
            {
                settings = NotificationSettings.Defaults(owner.Tenant.TenantId);
                _db.NotificationSettings.Add(settings);
            }

            settings.Apply(valid!, now);
            return null;
        }

        private async Task<Refusal?> SaveEmailAsync(ImportItem item, CancellationToken ct)
        {
            var email = source.Email!;
            if (!EmailSettings.TryValidate(email.Host, email.Port, email.Username, email.FromAddress, email.FromName, out var errors))
            {
                return Refusal.Invalid(errors.Keys);
            }

            SmtpSecurity? security = email.Security switch
            {
                "none" => SmtpSecurity.None,
                "startTls" => SmtpSecurity.StartTls,
                "sslOnConnect" => SmtpSecurity.SslOnConnect,
                _ => null,
            };
            if (security is null)
            {
                return Refusal.Invalid(["security"]);
            }

            var password = source.IncludesSecrets ? email.Password : null;
            if (password is { Length: > 1024 } || password?.Any(char.IsControl) == true)
            {
                return Refusal.Invalid([ImportKinds.SecretField]);
            }

            var settings = await _db.EmailSettings.SingleOrDefaultAsync(ct);
            if (settings is null)
            {
                settings = EmailSettings.Create(owner.Tenant.TenantId);
                _db.EmailSettings.Add(settings);
            }

            settings.Apply(
                email.Host,
                email.Port,
                security.Value,
                email.Username,
                string.IsNullOrEmpty(password) ? null : owner.Protector.Protect(EmailConnection.PasswordPurpose, password),
                source.IncludesSecrets && !email.HasPassword,
                email.FromAddress,
                email.FromName,
                now);
            return null;
        }

        private async Task<Refusal?> SaveThresholdsAsync(ImportItem item, CancellationToken ct)
        {
            var thresholds = source.AlertThresholds!;
            if (!AlertThresholds.TryValidate(thresholds.QuotaWarningPercent, thresholds.LateFactor, out var errors))
            {
                return Refusal.Invalid(errors.Keys);
            }

            var settings = await _db.AlertThresholds.SingleOrDefaultAsync(ct);
            if (settings is null)
            {
                settings = AlertThresholds.Create(owner.Tenant.TenantId);
                _db.AlertThresholds.Add(settings);
            }

            settings.Apply(thresholds.QuotaWarningPercent, thresholds.LateFactor, now);
            return null;
        }

        private static async Task<Refusal?> DeleteSingletonAsync<T>(DbSet<T> set, CancellationToken ct)
            where T : class
        {
            if (await set.SingleOrDefaultAsync(ct) is { } row)
            {
                set.Remove(row);
            }

            return null;
        }

        // Brand (global in v1) -----------------------------------------------------------------------------------

        private async Task<Refusal?> SaveBrandAsync(ImportItem item, CancellationToken ct)
        {
            var settings = await _db.BrandSettings.SingleOrDefaultAsync(ct);
            var wanted = new Dictionary<string, string>(
                mode == ImportMode.Replace ? [] : settings?.GetOverrides() ?? new Dictionary<string, string>(),
                StringComparer.Ordinal);
            foreach (var (field, value) in source.Brand?.Overrides ?? new Dictionary<string, string>())
            {
                wanted[field] = value;
            }

            var errors = BrandResolver.Validate(wanted.ToDictionary(p => p.Key, p => (string?)p.Value, StringComparer.Ordinal));
            if (errors.Count > 0)
            {
                return Refusal.Invalid(errors.Keys);
            }

            if (settings is null)
            {
                settings = BrandSettings.Create(now);
                _db.BrandSettings.Add(settings);
            }

            settings.SetOverrides(wanted, now);
            BrandChanged = true;
            return null;
        }

        private async Task<Refusal?> SaveAssetAsync(ImportItem item, CancellationToken ct)
        {
            var asset = (source.Brand?.Assets ?? []).First(a => string.Equals(a.Slot, item.Key, StringComparison.Ordinal));
            if (!BrandAssetSlots.TryParse(asset.Slot, out var slot))
            {
                return Refusal.Invalid(["slot"]);
            }

            var inspection = BrandAssetInspector.Inspect(asset.Data, owner.BrandingOptions.Value.MaxAssetBytes);
            if (!inspection.IsValid)
            {
                return Refusal.Of("asset_invalid", "data");
            }

            var existing = await _db.BrandAssets.SingleOrDefaultAsync(a => a.Slot == slot, ct);
            if (existing is null)
            {
                _db.BrandAssets.Add(BrandAsset.Create(slot, inspection, asset.Data, now));
            }
            else
            {
                existing.Replace(inspection, asset.Data, now);
            }

            BrandChanged = true;
            return null;
        }

        private async Task<Refusal?> DeleteAssetAsync(ImportItem item)
        {
            if (BrandAssetSlots.TryParse(item.Key, out var slot) && await _db.BrandAssets.SingleOrDefaultAsync(a => a.Slot == slot) is { } existing)
            {
                _db.BrandAssets.Remove(existing);
                BrandChanged = true;
            }

            return null;
        }

        private static bool IsTokenObject(string? json)
        {
            if (json is null)
            {
                return true;
            }

            if (json.Length > RcloneTokenParser.MaxInputLength)
            {
                return false;
            }

            try
            {
                using var document = JsonDocument.Parse(json);
                return document.RootElement.ValueKind == JsonValueKind.Object;
            }
            catch (JsonException)
            {
                return false;
            }
        }
    }
}
