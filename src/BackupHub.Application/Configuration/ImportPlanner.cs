using System.Text.Json;
using BackupHub.Application.Jobs;
using BackupHub.Domain.Jobs;
using BackupHub.Domain.Notifications;

namespace BackupHub.Application.Configuration;

/// <summary>The kinds of entries an import names in its preview.</summary>
public static class ImportKinds
{
    public const string Agent = "agent";
    public const string Label = "label";
    public const string Destination = "destination";
    public const string Repository = "repository";
    public const string DatabaseInstance = "databaseInstance";
    public const string Job = "job";
    public const string JobTemplate = "jobTemplate";
    public const string Channel = "channel";
    public const string Rule = "rule";
    public const string MessageTemplate = "messageTemplate";
    public const string NotificationSettings = "notificationSettings";
    public const string Email = "email";
    public const string AlertThresholds = "alertThresholds";
    public const string Brand = "brand";
    public const string BrandAsset = "brandAsset";

    /// <summary>The field name a changed secret is reported under: its value never is.</summary>
    public const string SecretField = "secret";
}

/// <summary>Stable reasons of a skipped or conflicting entry, for the preview and the front's labels.</summary>
public static class ImportReasons
{
    public const string AgentUnresolved = "agent_unresolved";
    public const string AgentMapInvalid = "agent_map_invalid";
    public const string AgentMappedTwice = "agent_mapped_twice";
    public const string RepositoryMissing = "repository_missing";
    public const string RepositoryPathDiffers = "repository_path_differs";
    public const string RepositoryPasswordDiffers = "repository_password_differs";
    public const string InstanceSkipped = "instance_skipped";
    public const string JobSkipped = "job_skipped";
    public const string JobDestinationDiffers = "job_destination_differs";
    public const string KindDiffers = "kind_differs";
    public const string ChannelTypeDiffers = "channel_type_differs";
    public const string ChannelSkipped = "channel_skipped";
    public const string FilterUnresolved = "filter_unresolved";
    public const string SecretMissing = "secret_missing";
    public const string DestinationMissing = "destination_missing";
}

/// <summary>An agent of the target, as the import sees it: only active agents can receive configuration.</summary>
public sealed record TargetAgent(Guid Id, string Name, string Hostname, bool Active);

/// <param name="Ids">Identifier in the file to identifier on the target, for every agent and entry matched.</param>
public sealed record ImportPlan(
    IReadOnlyList<AgentResolution> Agents,
    IReadOnlyList<ImportItem> Items,
    IReadOnlyDictionary<Guid, Guid> Ids);

/// <summary>
/// Works out what an import does (F45), without touching anything: how the agents of the file map to the target's,
/// which entry of the file matches which of the target (identifier first, then the natural key: name, or agent and
/// name), and which fields differ once the references are rewritten. Validation against the target (roots, hooks,
/// limits...) is the applier's, in the rolled-back transaction of the preview.
/// </summary>
public static class ImportPlanner
{
    private static readonly StringComparer Text = StringComparer.OrdinalIgnoreCase;

    public static ImportPlan Plan(
        ConfigurationPayload source,
        ConfigurationPayload target,
        IReadOnlyList<TargetAgent> targetAgents,
        ImportMode mode,
        IReadOnlyDictionary<Guid, Guid>? agentMap)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(targetAgents);
        var state = new PlanState(source, target, mode);
        state.ResolveAgents(targetAgents, agentMap ?? new Dictionary<Guid, Guid>());
        state.PlanLabels();
        state.PlanDestinations();
        state.PlanRepositories();
        state.PlanDatabaseInstances();
        state.PlanJobs();
        state.PlanJobTemplates();
        state.PlanChannels();
        state.PlanRules();
        state.PlanMessageTemplates();
        state.PlanSettings();
        state.PlanBrand();
        return new ImportPlan(state.Agents, state.Items, state.Ids);
    }

    /// <summary>The names of the fields whose JSON differs, in the given order.</summary>
    public static IReadOnlyList<string> ChangedFields(params (string Name, object? Source, object? Target)[] fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        return [.. fields.Where(f => !JsonEquals(f.Source, f.Target)).Select(f => f.Name)];
    }

    /// <summary>The job's settings with its database sources pointing to the target's instances.</summary>
    public static JobInput RemapJob(JobInput input, Func<Guid, Guid> map)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(map);
        return input with
        {
            Sources = input.Sources?.Select(s => s?.InstanceId is { } id ? s with { InstanceId = map(id) } : s).ToArray(),
        };
    }

    /// <summary>The rule's settings with its channel and filter pointing to the target's entries.</summary>
    public static NotificationRuleInput RemapRule(NotificationRuleInput input, Func<Guid, Guid> map)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(map);
        var filter = input.Filter;
        return input with
        {
            ChannelId = input.ChannelId is { } channel ? map(channel) : null,
            Filter = filter is null
                ? null
                : new RuleFilterInput(
                    filter.AgentIds?.Select(map).ToArray(),
                    filter.GroupIds?.Select(map).ToArray(),
                    filter.JobIds?.Select(map).ToArray()),
        };
    }

    private static bool JsonEquals(object? left, object? right) =>
        string.Equals(JsonSerializer.Serialize(left, JsonSerializerOptions.Web), JsonSerializer.Serialize(right, JsonSerializerOptions.Web), StringComparison.Ordinal);

    private sealed class PlanState(ConfigurationPayload source, ConfigurationPayload target, ImportMode mode)
    {
        private readonly Dictionary<Guid, AgentReference> _sourceAgents = source.Agents.GroupBy(a => a.Id).ToDictionary(g => g.Key, g => g.First());
        private readonly HashSet<Guid> _skipped = [];

        public List<AgentResolution> Agents { get; } = [];

        public List<ImportItem> Items { get; } = [];

        public Dictionary<Guid, Guid> Ids { get; } = [];

        private bool Replace => mode == ImportMode.Replace;

        /// <summary>The target identifier of a matched entry; the file's own for an entry still to add (it then differs anyway).</summary>
        private Guid Map(Guid id) => Ids.TryGetValue(id, out var mapped) ? mapped : id;

        private bool Resolved(Guid agentId) => Ids.ContainsKey(agentId) && _sourceAgents.ContainsKey(agentId);

        private string AgentName(Guid agentId) => _sourceAgents.TryGetValue(agentId, out var agent) ? agent.Name : agentId.ToString();

        public void ResolveAgents(IReadOnlyList<TargetAgent> targetAgents, IReadOnlyDictionary<Guid, Guid> agentMap)
        {
            var active = targetAgents.Where(a => a.Active).ToDictionary(a => a.Id);
            var used = new Dictionary<Guid, Guid>();
            foreach (var agent in _sourceAgents.Values.OrderBy(a => a.Name, Text).ThenBy(a => a.Id))
            {
                var candidates = active.Values
                    .Where(t => Text.Equals(t.Name, agent.Name) || Text.Equals(t.Hostname, agent.Hostname))
                    .Select(t => t.Id)
                    .Order()
                    .ToArray();
                Guid? targetId = null;
                var match = AgentMatch.Unresolved;
                if (agentMap.TryGetValue(agent.Id, out var mapped))
                {
                    if (active.ContainsKey(mapped))
                    {
                        targetId = mapped;
                        match = AgentMatch.Mapped;
                    }
                    else
                    {
                        Items.Add(new ImportItem(ImportKinds.Agent, agent.Name, agent.Id, mapped, ImportAction.Conflict, [], ImportReasons.AgentMapInvalid));
                    }
                }
                else if (active.ContainsKey(agent.Id))
                {
                    targetId = agent.Id;
                    match = AgentMatch.SameId;
                }

                if (targetId is { } resolved)
                {
                    if (used.TryGetValue(resolved, out var other))
                    {
                        Items.Add(new ImportItem(ImportKinds.Agent, agent.Name, agent.Id, resolved, ImportAction.Conflict, [], ImportReasons.AgentMappedTwice));
                        Items.Add(new ImportItem(ImportKinds.Agent, AgentName(other), other, resolved, ImportAction.Conflict, [], ImportReasons.AgentMappedTwice));
                    }

                    used[resolved] = agent.Id;
                    Ids[agent.Id] = resolved;
                }

                Agents.Add(new AgentResolution(agent.Id, agent.Name, agent.Hostname, targetId, match, candidates));
            }
        }

        public void PlanLabels()
        {
            var matched = new HashSet<Guid>();
            foreach (var label in source.Labels.OrderBy(l => l.Kind, StringComparer.Ordinal).ThenBy(l => l.Name, Text))
            {
                var key = $"{label.Kind}: {label.Name}";
                var existing = target.Labels.FirstOrDefault(t => t.Id == label.Id && !matched.Contains(t.Id))
                    ?? target.Labels.FirstOrDefault(t => !matched.Contains(t.Id) && string.Equals(t.Kind, label.Kind, StringComparison.Ordinal) && Text.Equals(t.Name, label.Name));
                var agents = label.AgentIds.Where(Resolved).Select(Map).Distinct().Order().ToArray();
                if (existing is null)
                {
                    Items.Add(new ImportItem(ImportKinds.Label, key, label.Id, null, ImportAction.Add, []));
                    continue;
                }

                matched.Add(existing.Id);
                Ids[label.Id] = existing.Id;
                if (!string.Equals(existing.Kind, label.Kind, StringComparison.Ordinal))
                {
                    Items.Add(new ImportItem(ImportKinds.Label, key, label.Id, existing.Id, ImportAction.Conflict, [], ImportReasons.KindDiffers));
                    continue;
                }

                var current = existing.AgentIds.Order().ToArray();
                var wanted = Replace ? agents : [.. current.Union(agents).Order()];
                Items.Add(Change(ImportKinds.Label, key, label.Id, existing.Id, ChangedFields(
                    ("name", label.Name, existing.Name),
                    ("color", label.Color, existing.Color),
                    ("agents", wanted, current))));
            }

            DeleteUnmatched(ImportKinds.Label, target.Labels, matched, l => l.Id, l => $"{l.Kind}: {l.Name}");
        }

        public void PlanDestinations()
        {
            var matched = new HashSet<Guid>();
            foreach (var destination in source.Destinations.OrderBy(d => d.Name, Text))
            {
                var existing = target.Destinations.FirstOrDefault(t => t.Id == destination.Id && !matched.Contains(t.Id))
                    ?? target.Destinations.FirstOrDefault(t => !matched.Contains(t.Id) && Text.Equals(t.Name, destination.Name));
                if (existing is null)
                {
                    // Without its OAuth client, a new destination could never be authorised: left out, with what uses it.
                    if (destination.Secrets is null)
                    {
                        Skip(ImportKinds.Destination, destination.Name, destination.Id, ImportReasons.SecretMissing);
                    }
                    else
                    {
                        Items.Add(new ImportItem(ImportKinds.Destination, destination.Name, destination.Id, null, ImportAction.Add, []));
                    }

                    continue;
                }

                matched.Add(existing.Id);
                Ids[destination.Id] = existing.Id;
                var fields = ChangedFields(("name", destination.Name, existing.Name), ("rootFolder", destination.RootFolder, existing.RootFolder)).ToList();
                if (source.IncludesSecrets && destination.Secrets is not null && !JsonEquals(destination.Secrets, existing.Secrets))
                {
                    fields.Add(ImportKinds.SecretField);
                }

                Items.Add(Change(ImportKinds.Destination, destination.Name, destination.Id, existing.Id, fields));
            }

            DeleteUnmatched(ImportKinds.Destination, target.Destinations, matched, d => d.Id, d => d.Name);
        }

        public void PlanRepositories()
        {
            foreach (var repository in source.Repositories.OrderBy(r => r.Path, StringComparer.Ordinal))
            {
                var key = $"{AgentName(repository.AgentId)} / {repository.Path}";
                if (!Resolved(repository.AgentId))
                {
                    Skip(ImportKinds.Repository, key, repository.Id, ImportReasons.AgentUnresolved);
                    continue;
                }

                if (_skipped.Contains(repository.DestinationId) || !source.Destinations.Any(d => d.Id == repository.DestinationId))
                {
                    Skip(ImportKinds.Repository, key, repository.Id, ImportReasons.DestinationMissing);
                    continue;
                }

                var agent = Map(repository.AgentId);
                var destination = Map(repository.DestinationId);
                var existing = target.Repositories.FirstOrDefault(t => t.AgentId == agent && t.DestinationId == destination);
                if (existing is null)
                {
                    if (repository.Password is null)
                    {
                        Skip(ImportKinds.Repository, key, repository.Id, ImportReasons.RepositoryMissing);
                    }
                    else
                    {
                        Items.Add(new ImportItem(ImportKinds.Repository, key, repository.Id, null, ImportAction.Add, []));
                    }

                    continue;
                }

                Ids[repository.Id] = existing.Id;
                if (!string.Equals(existing.Path, repository.Path, StringComparison.Ordinal))
                {
                    Items.Add(new ImportItem(ImportKinds.Repository, key, repository.Id, existing.Id, ImportAction.Conflict, ["path"], ImportReasons.RepositoryPathDiffers));
                }
                else if (repository.Password is not null && existing.Password is not null && !string.Equals(repository.Password, existing.Password, StringComparison.Ordinal))
                {
                    // Another password would lock out the backups already made: never replaced by an import.
                    Items.Add(new ImportItem(ImportKinds.Repository, key, repository.Id, existing.Id, ImportAction.Conflict, [ImportKinds.SecretField], ImportReasons.RepositoryPasswordDiffers));
                }
                else
                {
                    Items.Add(Change(ImportKinds.Repository, key, repository.Id, existing.Id, ChangedFields(("integrity", repository.Integrity, existing.Integrity))));
                }
            }
        }

        public void PlanDatabaseInstances()
        {
            var matched = new HashSet<Guid>();
            foreach (var instance in source.DatabaseInstances.OrderBy(i => AgentName(i.AgentId), Text).ThenBy(i => i.Settings.Name, Text))
            {
                var key = $"{AgentName(instance.AgentId)} / {instance.Settings.Name}";
                if (!Resolved(instance.AgentId))
                {
                    Skip(ImportKinds.DatabaseInstance, key, instance.Id, ImportReasons.AgentUnresolved);
                    continue;
                }

                var agent = Map(instance.AgentId);
                var existing = target.DatabaseInstances.FirstOrDefault(t => t.Id == instance.Id && t.AgentId == agent && !matched.Contains(t.Id))
                    ?? target.DatabaseInstances.FirstOrDefault(t => !matched.Contains(t.Id) && t.AgentId == agent && Text.Equals(t.Settings.Name, instance.Settings.Name));
                if (existing is null)
                {
                    Items.Add(new ImportItem(ImportKinds.DatabaseInstance, key, instance.Id, null, ImportAction.Add, [], instance.HasPassword && instance.Password is null ? ImportReasons.SecretMissing : null));
                    continue;
                }

                matched.Add(existing.Id);
                Ids[instance.Id] = existing.Id;
                var fields = ChangedFields(("settings", instance.Settings, existing.Settings)).ToList();
                if (source.IncludesSecrets && (instance.HasPassword != existing.HasPassword || !string.Equals(instance.Password, existing.Password, StringComparison.Ordinal)))
                {
                    fields.Add(ImportKinds.SecretField);
                }

                Items.Add(Change(ImportKinds.DatabaseInstance, key, instance.Id, existing.Id, fields));
            }

            DeleteUnmatched(ImportKinds.DatabaseInstance, target.DatabaseInstances, matched, i => i.Id, i => i.Settings.Name ?? string.Empty);
        }

        public void PlanJobs()
        {
            var matched = new HashSet<Guid>();
            var repositories = Items.Where(i => i.Kind == ImportKinds.Repository && i.Action is ImportAction.Add or ImportAction.Update or ImportAction.Unchanged)
                .Select(i => source.Repositories.First(r => r.Id == i.SourceId))
                .Select(r => (Map(r.AgentId), Map(r.DestinationId)))
                .Concat(target.Repositories.Select(r => (r.AgentId, r.DestinationId)))
                .ToHashSet();
            foreach (var job in source.Jobs.OrderBy(j => AgentName(j.AgentId), Text).ThenBy(j => j.Settings.Name, Text))
            {
                var key = $"{AgentName(job.AgentId)} / {job.Settings.Name}";
                if (!Resolved(job.AgentId))
                {
                    Skip(ImportKinds.Job, key, job.Id, ImportReasons.AgentUnresolved);
                    continue;
                }

                if (_skipped.Contains(job.DestinationId) || !source.Destinations.Any(d => d.Id == job.DestinationId))
                {
                    Skip(ImportKinds.Job, key, job.Id, ImportReasons.DestinationMissing);
                    continue;
                }

                var instances = (job.Settings.Sources ?? []).Where(s => s?.InstanceId is not null).Select(s => s!.InstanceId!.Value).ToArray();
                if (instances.Any(id => _skipped.Contains(id) || !source.DatabaseInstances.Any(i => i.Id == id)))
                {
                    Skip(ImportKinds.Job, key, job.Id, ImportReasons.InstanceSkipped);
                    continue;
                }

                var agent = Map(job.AgentId);
                var destination = Map(job.DestinationId);
                if (!repositories.Contains((agent, destination)))
                {
                    Skip(ImportKinds.Job, key, job.Id, ImportReasons.RepositoryMissing);
                    continue;
                }

                var existing = target.Jobs.FirstOrDefault(t => t.Id == job.Id && t.AgentId == agent && !matched.Contains(t.Id))
                    ?? target.Jobs.FirstOrDefault(t => !matched.Contains(t.Id) && t.AgentId == agent && Text.Equals(t.Settings.Name, job.Settings.Name));
                if (existing is null)
                {
                    Items.Add(new ImportItem(ImportKinds.Job, key, job.Id, null, ImportAction.Add, []));
                    continue;
                }

                matched.Add(existing.Id);
                Ids[job.Id] = existing.Id;
                if (existing.DestinationId != destination)
                {
                    Items.Add(new ImportItem(ImportKinds.Job, key, job.Id, existing.Id, ImportAction.Conflict, ["destination"], ImportReasons.JobDestinationDiffers));
                    continue;
                }

                Items.Add(Change(ImportKinds.Job, key, job.Id, existing.Id, ChangedFields(
                    ("settings", RemapJob(job.Settings, Map), existing.Settings),
                    ("restoreTest", job.RestoreTest, existing.RestoreTest))));
            }

            DeleteUnmatched(ImportKinds.Job, target.Jobs, matched, j => j.Id, j => j.Settings.Name ?? string.Empty);
        }

        public void PlanJobTemplates()
        {
            var matched = new HashSet<Guid>();
            foreach (var template in source.JobTemplates.OrderBy(t => t.Settings.Name, Text))
            {
                var name = template.Settings.Name ?? string.Empty;
                var existing = target.JobTemplates.FirstOrDefault(t => t.Id == template.Id && !matched.Contains(t.Id))
                    ?? target.JobTemplates.FirstOrDefault(t => !matched.Contains(t.Id) && Text.Equals(t.Settings.Name, name));
                if (existing is null)
                {
                    Items.Add(new ImportItem(ImportKinds.JobTemplate, name, template.Id, null, ImportAction.Add, []));
                    continue;
                }

                matched.Add(existing.Id);
                Ids[template.Id] = existing.Id;
                Items.Add(Change(ImportKinds.JobTemplate, name, template.Id, existing.Id, ChangedFields(("settings", template.Settings, existing.Settings))));
            }

            DeleteUnmatched(ImportKinds.JobTemplate, target.JobTemplates, matched, t => t.Id, t => t.Settings.Name ?? string.Empty);
        }

        public void PlanChannels()
        {
            var matched = new HashSet<Guid>();
            foreach (var channel in source.Channels.OrderByDescending(c => c.IsDefault).ThenBy(c => c.Name, Text))
            {
                var existing = channel.IsDefault
                    ? target.Channels.FirstOrDefault(t => t.IsDefault)
                    : target.Channels.FirstOrDefault(t => t.Id == channel.Id && !matched.Contains(t.Id))
                        ?? target.Channels.FirstOrDefault(t => !matched.Contains(t.Id) && !t.IsDefault && string.Equals(t.Type, channel.Type, StringComparison.Ordinal) && Text.Equals(t.Name, channel.Name));
                var missingSecret = channel.Secrets is null && !string.Equals(channel.Type, "email", StringComparison.Ordinal);
                if (existing is null)
                {
                    Items.Add(new ImportItem(ImportKinds.Channel, channel.Name, channel.Id, null, ImportAction.Add, [], missingSecret ? ImportReasons.SecretMissing : null));
                    continue;
                }

                matched.Add(existing.Id);
                Ids[channel.Id] = existing.Id;
                if (!string.Equals(existing.Type, channel.Type, StringComparison.Ordinal))
                {
                    _skipped.Add(channel.Id);
                    Items.Add(new ImportItem(ImportKinds.Channel, channel.Name, channel.Id, existing.Id, ImportAction.Conflict, ["type"], ImportReasons.ChannelTypeDiffers));
                    continue;
                }

                var fields = ChangedFields(
                    ("name", channel.Name, existing.Name),
                    ("enabled", channel.Enabled, existing.Enabled),
                    ("recipients", channel.Recipients, existing.Recipients),
                    ("chatId", channel.ChatId, existing.ChatId)).ToList();
                if (source.IncludesSecrets && channel.Secrets is not null && !JsonEquals(channel.Secrets, existing.Secrets))
                {
                    fields.Add(ImportKinds.SecretField);
                }

                Items.Add(Change(ImportKinds.Channel, channel.Name, channel.Id, existing.Id, fields));
            }

            DeleteUnmatched(ImportKinds.Channel, target.Channels.Where(c => !c.IsDefault).ToArray(), matched, c => c.Id, c => c.Name);
        }

        public void PlanRules()
        {
            var matched = new HashSet<Guid>();
            var groups = source.Labels.Where(l => string.Equals(l.Kind, "group", StringComparison.Ordinal)).Select(l => l.Id).ToHashSet();
            foreach (var rule in source.Rules.OrderBy(r => r.Settings.Name, Text))
            {
                var settings = rule.Settings;
                var name = settings.Name ?? string.Empty;
                if (settings.ChannelId is not { } channel || _skipped.Contains(channel) || !source.Channels.Any(c => c.Id == channel))
                {
                    Skip(ImportKinds.Rule, name, rule.Id, ImportReasons.ChannelSkipped);
                    continue;
                }

                // A reference left out would widen the rule (an empty filter watches everything): the rule is left out.
                var filter = settings.Filter;
                if ((filter?.AgentIds ?? []).Any(id => !Resolved(id))
                    || (filter?.GroupIds ?? []).Any(id => !groups.Contains(id))
                    || (filter?.JobIds ?? []).Any(id => _skipped.Contains(id) || !source.Jobs.Any(j => j.Id == id)))
                {
                    Skip(ImportKinds.Rule, name, rule.Id, ImportReasons.FilterUnresolved);
                    continue;
                }

                var existing = target.Rules.FirstOrDefault(t => t.Id == rule.Id && !matched.Contains(t.Id))
                    ?? target.Rules.FirstOrDefault(t => !matched.Contains(t.Id)
                        && string.Equals(t.Settings.Event, settings.Event, StringComparison.Ordinal)
                        && Text.Equals(t.Settings.Name, name));
                if (existing is null)
                {
                    Items.Add(new ImportItem(ImportKinds.Rule, name, rule.Id, null, ImportAction.Add, []));
                    continue;
                }

                matched.Add(existing.Id);
                Ids[rule.Id] = existing.Id;
                Items.Add(Change(ImportKinds.Rule, name, rule.Id, existing.Id, ChangedFields(("settings", RemapRule(settings, Map), existing.Settings))));
            }

            DeleteUnmatched(ImportKinds.Rule, target.Rules, matched, r => r.Id, r => r.Settings.Name ?? string.Empty);
        }

        public void PlanMessageTemplates()
        {
            static string KeyOf(MessageTemplateExport t) => $"{t.Event}/{t.Locale}/{t.Kind}";
            var targets = target.MessageTemplates.ToDictionary(KeyOf, StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var template in source.MessageTemplates.OrderBy(KeyOf, StringComparer.Ordinal))
            {
                var key = KeyOf(template);
                if (!seen.Add(key))
                {
                    continue;
                }

                Items.Add(targets.TryGetValue(key, out var existing)
                    ? Change(ImportKinds.MessageTemplate, key, null, null, ChangedFields(("content", template.Content, existing.Content)))
                    : new ImportItem(ImportKinds.MessageTemplate, key, null, null, ImportAction.Add, []));
            }

            if (Replace)
            {
                Items.AddRange(targets.Keys.Where(k => !seen.Contains(k)).Order(StringComparer.Ordinal)
                    .Select(k => new ImportItem(ImportKinds.MessageTemplate, k, null, null, ImportAction.Delete, [])));
            }
        }

        public void PlanSettings()
        {
            Singleton(ImportKinds.NotificationSettings, source.NotificationSettings, target.NotificationSettings, (s, t) => ChangedFields(("settings", s, t)));
            Singleton(ImportKinds.Email, source.Email, target.Email, (s, t) =>
            {
                var fields = ChangedFields(
                    ("host", s.Host, t.Host),
                    ("port", s.Port, t.Port),
                    ("security", s.Security, t.Security),
                    ("username", s.Username, t.Username),
                    ("fromAddress", s.FromAddress, t.FromAddress),
                    ("fromName", s.FromName, t.FromName)).ToList();
                if (source.IncludesSecrets && (s.HasPassword != t.HasPassword || !string.Equals(s.Password, t.Password, StringComparison.Ordinal)))
                {
                    fields.Add(ImportKinds.SecretField);
                }

                return fields;
            });
            Singleton(ImportKinds.AlertThresholds, source.AlertThresholds, target.AlertThresholds, (s, t) => ChangedFields(("thresholds", s, t)));
        }

        public void PlanBrand()
        {
            var overrides = (IReadOnlyDictionary<string, string>?)source.Brand?.Overrides ?? new Dictionary<string, string>();
            var current = (IReadOnlyDictionary<string, string>?)target.Brand?.Overrides ?? new Dictionary<string, string>();
            if (overrides.Count > 0 || (Replace && current.Count > 0))
            {
                // Merge keeps the target's other values; replace keeps only the file's.
                var wanted = new Dictionary<string, string>(Replace ? [] : current, StringComparer.Ordinal);
                foreach (var (field, value) in overrides)
                {
                    wanted[field] = value;
                }

                var changed = wanted.Keys.Union(current.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal)
                    .Where(k => !string.Equals(wanted.GetValueOrDefault(k), current.GetValueOrDefault(k), StringComparison.Ordinal))
                    .ToArray();
                Items.Add(Change(ImportKinds.Brand, ImportKinds.Brand, null, null, changed));
            }

            var assets = (source.Brand?.Assets ?? []).GroupBy(a => a.Slot, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var existing = (target.Brand?.Assets ?? []).ToDictionary(a => a.Slot, StringComparer.Ordinal);
            foreach (var (slot, asset) in assets.OrderBy(a => a.Key, StringComparer.Ordinal))
            {
                Items.Add(existing.TryGetValue(slot, out var stored)
                    ? Change(ImportKinds.BrandAsset, slot, null, null, asset.Data.AsSpan().SequenceEqual(stored.Data) ? [] : ["data"])
                    : new ImportItem(ImportKinds.BrandAsset, slot, null, null, ImportAction.Add, []));
            }

            if (Replace)
            {
                Items.AddRange(existing.Keys.Where(k => !assets.ContainsKey(k)).Order(StringComparer.Ordinal)
                    .Select(k => new ImportItem(ImportKinds.BrandAsset, k, null, null, ImportAction.Delete, [])));
            }
        }

        private void Singleton<T>(string kind, T? wanted, T? current, Func<T, T, IReadOnlyList<string>> diff)
            where T : class
        {
            if (wanted is null)
            {
                if (current is not null && Replace)
                {
                    Items.Add(new ImportItem(kind, kind, null, null, ImportAction.Delete, []));
                }

                return;
            }

            Items.Add(current is null
                ? new ImportItem(kind, kind, null, null, ImportAction.Add, [])
                : Change(kind, kind, null, null, diff(wanted, current)));
        }

        private void Skip(string kind, string key, Guid sourceId, string reason)
        {
            _skipped.Add(sourceId);
            Items.Add(new ImportItem(kind, key, sourceId, null, ImportAction.Skip, [], reason));
        }

        private void DeleteUnmatched<T>(string kind, IReadOnlyList<T> targets, HashSet<Guid> matched, Func<T, Guid> id, Func<T, string> key)
        {
            if (!Replace)
            {
                return;
            }

            Items.AddRange(targets.Where(t => !matched.Contains(id(t))).OrderBy(key, Text)
                .Select(t => new ImportItem(kind, key(t), null, id(t), ImportAction.Delete, [])));
        }

        private static ImportItem Change(string kind, string key, Guid? sourceId, Guid? targetId, IReadOnlyList<string> fields) =>
            new(kind, key, sourceId, targetId, fields.Count == 0 ? ImportAction.Unchanged : ImportAction.Update, fields);
    }
}
