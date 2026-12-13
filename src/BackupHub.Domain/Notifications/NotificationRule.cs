using BackupHub.Domain.Alerts;

namespace BackupHub.Domain.Notifications;

/// <summary>Which agents, groups and jobs a rule watches; an empty list does not narrow.</summary>
public sealed record RuleFilter(IReadOnlyList<Guid> AgentIds, IReadOnlyList<Guid> GroupIds, IReadOnlyList<Guid> JobIds)
{
    public const int MaxItems = 50;

    public static readonly RuleFilter Any = new([], [], []);

    public static RuleFilter Job(Guid jobId) => new([], [], [jobId]);

    public bool IsEmpty => AgentIds.Count == 0 && GroupIds.Count == 0 && JobIds.Count == 0;
}

public sealed record RuleFilterInput(IReadOnlyList<Guid>? AgentIds, IReadOnlyList<Guid>? GroupIds, IReadOnlyList<Guid>? JobIds);

/// <summary>A rule as received from the API; absent fields take the defaults.</summary>
/// <param name="Threshold">Minutes offline (<see cref="NotificationEvent.AgentOffline"/>), days before expiry
/// (<see cref="NotificationEvent.CertificateExpiring"/>) or percent of the account (<see cref="NotificationEvent.QuotaNearlyFull"/>).</param>
public sealed record NotificationRuleInput(
    string? Name,
    string? Event,
    Guid? ChannelId,
    bool? Enabled,
    RuleFilterInput? Filter,
    IReadOnlyList<string?>? Recipients,
    int? Threshold,
    int? CooldownMinutes,
    int? GroupSeconds,
    bool? NotifyRecovery);

/// <summary>What happened, and to what: the agent and the job a rule's filter is matched against.</summary>
/// <param name="SubjectKey">What two « identical » notifications share (<c>job:…</c>, <c>agent:…</c>...): the minimal
/// delay between two of them counts per rule, event and subject.</param>
/// <param name="EventKey">Names this very occurrence: the same occurrence is never notified twice by a rule.</param>
public sealed record NotificationOccurrence(
    NotificationEvent Event,
    string SubjectKey,
    string EventKey,
    Guid? AgentId,
    Guid? JobId,
    NotificationModel Model);

/// <summary>
/// A notification rule (phase 08): an event, a filter, a channel, and the anti-burst settings (a minimal delay between
/// two identical notifications, and the grouping of the notifications of a burst into one message). The rules of a job's
/// « E-mail alerts » section (F36) belong to that job (<see cref="OwnerJobId"/>): they are changed with the job only.
/// </summary>
public sealed class NotificationRule
{
    public const int NameMaxLength = 100;
    public const int DefaultCooldownMinutes = 30;
    public const int MaxCooldownMinutes = 24 * 60;
    public const int MaxGroupSeconds = 3600;
    public const int DefaultOfflineMinutes = 15;
    public const int MinOfflineMinutes = 5;
    public const int MaxOfflineMinutes = 7 * 24 * 60;
    public const int DefaultCertificateDays = 14;
    public const int MaxCertificateDays = 60;

    private NotificationRule()
    {
    }

    public Guid Id { get; private init; }

    public Guid TenantId { get; private init; }

    public string Name { get; private set; } = string.Empty;

    public NotificationEvent Event { get; private set; }

    public Guid ChannelId { get; private set; }

    public bool Enabled { get; private set; }

    public RuleFilter Filter { get; private set; } = RuleFilter.Any;

    /// <summary>E-mail only: replaces the channel's recipients; empty: the channel's.</summary>
    public IReadOnlyList<string> Recipients { get; private set; } = [];

    /// <summary>See <see cref="NotificationRuleInput.Threshold"/>; null: the default of the event.</summary>
    public int? Threshold { get; private set; }

    public int CooldownMinutes { get; private set; }

    /// <summary>0: each notification goes alone. Otherwise the notifications of the next seconds join the first one.</summary>
    public int GroupSeconds { get; private set; }

    /// <summary>A failure, a lateness or an offline agent reported by this rule is followed by its recovery.</summary>
    public bool NotifyRecovery { get; private set; }

    /// <summary>The job whose e-mail alerts this rule carries (F36); null for a rule of the Notifications page.</summary>
    public Guid? OwnerJobId { get; private init; }

    public DateTimeOffset CreatedAt { get; private init; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public int OfflineMinutes => Threshold ?? DefaultOfflineMinutes;

    public int CertificateDays => Threshold ?? DefaultCertificateDays;

    public static NotificationRule Create(Guid id, ValidRule rule, Guid? ownerJobId, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(rule);
        var created = new NotificationRule { Id = id, OwnerJobId = ownerJobId, CreatedAt = now.ToUniversalTime() };
        created.Apply(rule, now);
        return created;
    }

    public void Apply(ValidRule rule, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(rule);
        Name = rule.Name;
        Event = rule.Event;
        ChannelId = rule.ChannelId;
        Enabled = rule.Enabled;
        Filter = rule.Filter;
        Recipients = rule.Recipients;
        Threshold = rule.Threshold;
        CooldownMinutes = rule.CooldownMinutes;
        GroupSeconds = rule.GroupSeconds;
        NotifyRecovery = rule.NotifyRecovery;
        UpdatedAt = now.ToUniversalTime();
    }

    /// <summary>Whether the rule watches this agent and job. <paramref name="agentGroups"/>: the groups of the agent.</summary>
    public bool Matches(Guid? agentId, Guid? jobId, IReadOnlyCollection<Guid> agentGroups)
    {
        ArgumentNullException.ThrowIfNull(agentGroups);
        if (Filter.JobIds.Count > 0 && (jobId is not { } job || !Filter.JobIds.Contains(job)))
        {
            return false;
        }

        if (Filter.AgentIds.Count > 0 && (agentId is not { } agent || !Filter.AgentIds.Contains(agent)))
        {
            return false;
        }

        return Filter.GroupIds.Count == 0 || (agentId is not null && Filter.GroupIds.Any(agentGroups.Contains));
    }

    /// <summary>Validates an input for a channel of <paramref name="channelType"/>; the existence of the ids is checked apart.</summary>
    public static bool TryValidate(NotificationRuleInput input, ChannelType channelType, out ValidRule rule, out Dictionary<string, string[]> errors)
    {
        ArgumentNullException.ThrowIfNull(input);
        errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        rule = null!;
        var name = input.Name?.Trim() ?? string.Empty;
        if (name.Length > NameMaxLength || name.Any(char.IsControl))
        {
            errors["name"] = [$"At most {NameMaxLength} characters, without control characters."];
        }

        if (!NotificationEvents.TryParse(input.Event, out var notificationEvent) || !NotificationEvents.IsSubscribable(notificationEvent))
        {
            errors["event"] = ["Unknown event. Expected one of: " + string.Join(", ", NotificationEvents.Subscribable.Select(NotificationEvents.Name)) + "."];
        }

        if (input.ChannelId is null || input.ChannelId == Guid.Empty)
        {
            errors["channelId"] = ["A channel is required."];
        }

        var filter = new RuleFilter(
            Distinct(input.Filter?.AgentIds),
            Distinct(input.Filter?.GroupIds),
            Distinct(input.Filter?.JobIds));
        if (filter.AgentIds.Count > RuleFilter.MaxItems || filter.GroupIds.Count > RuleFilter.MaxItems || filter.JobIds.Count > RuleFilter.MaxItems)
        {
            errors["filter"] = [$"At most {RuleFilter.MaxItems} agents, groups and jobs each."];
        }

        var recipients = new List<string>();
        foreach (var raw in input.Recipients ?? [])
        {
            var address = raw?.Trim() ?? string.Empty;
            if (!JobAlerts.IsAddress(address))
            {
                errors["recipients"] = ["Each recipient must be a plain e-mail address."];
                break;
            }

            if (!recipients.Contains(address, StringComparer.OrdinalIgnoreCase))
            {
                recipients.Add(address);
            }
        }

        if (recipients.Count > JobAlerts.MaxRecipients)
        {
            errors["recipients"] = [$"At most {JobAlerts.MaxRecipients} recipients."];
        }
        else if (recipients.Count > 0 && channelType != ChannelType.Email)
        {
            errors["recipients"] = ["Only an e-mail channel has recipients."];
        }

        var threshold = input.Threshold;
        switch (notificationEvent)
        {
            case NotificationEvent.AgentOffline when threshold is < MinOfflineMinutes or > MaxOfflineMinutes:
                errors["threshold"] = [$"Between {MinOfflineMinutes} and {MaxOfflineMinutes} minutes."];
                break;
            case NotificationEvent.CertificateExpiring when threshold is < 1 or > MaxCertificateDays:
                errors["threshold"] = [$"Between 1 and {MaxCertificateDays} days."];
                break;
            case NotificationEvent.QuotaNearlyFull when threshold is < AlertThresholds.QuotaMinPercent or > AlertThresholds.QuotaMaxPercent:
                errors["threshold"] = [$"Between {AlertThresholds.QuotaMinPercent} and {AlertThresholds.QuotaMaxPercent} percent."];
                break;
            case NotificationEvent.AgentOffline or NotificationEvent.CertificateExpiring or NotificationEvent.QuotaNearlyFull:
                break;
            default:
                threshold = null;
                break;
        }

        var cooldown = input.CooldownMinutes ?? DefaultCooldownMinutes;
        if (cooldown is < 0 or > MaxCooldownMinutes)
        {
            errors["cooldownMinutes"] = [$"Between 0 and {MaxCooldownMinutes} minutes."];
        }

        var group = input.GroupSeconds ?? 0;
        if (group is < 0 or > MaxGroupSeconds)
        {
            errors["groupSeconds"] = [$"Between 0 and {MaxGroupSeconds} seconds."];
        }

        if (notificationEvent == NotificationEvent.WeeklyReport && !filter.IsEmpty && !errors.ContainsKey("filter"))
        {
            // The report covers the whole tenant: a filter would only keep it from being sent.
            errors["filter"] = ["The weekly report covers every agent and job: no filter."];
        }

        var recovery = (input.NotifyRecovery ?? true) && NotificationEvents.HasRecovery(notificationEvent);
        if (NotificationChannel.IsPing(channelType))
        {
            // A monitor of Uptime Kuma or Healthchecks watches one job, and hears of every run (F31).
            if (notificationEvent is not (NotificationEvent.RunSucceeded or NotificationEvent.RunFailed) && !errors.ContainsKey("event"))
            {
                errors["event"] = ["A monitor channel only takes runSucceeded and runFailed."];
            }

            if (filter.JobIds.Count != 1 || filter.AgentIds.Count > 0 || filter.GroupIds.Count > 0)
            {
                errors["filter"] = ["A monitor channel watches exactly one job."];
            }

            cooldown = 0;
            group = 0;
            recovery = false;
        }

        if (errors.Count > 0)
        {
            return false;
        }

        rule = new ValidRule(name, notificationEvent, input.ChannelId!.Value, input.Enabled ?? true, filter, recipients, threshold, cooldown, group, recovery);
        return true;
    }

    private static List<Guid> Distinct(IReadOnlyList<Guid>? values) => values is null ? [] : [.. values.Where(v => v != Guid.Empty).Distinct()];
}

/// <summary>A rule that passed <see cref="NotificationRule.TryValidate"/>.</summary>
public sealed record ValidRule(
    string Name,
    NotificationEvent Event,
    Guid ChannelId,
    bool Enabled,
    RuleFilter Filter,
    IReadOnlyList<string> Recipients,
    int? Threshold,
    int CooldownMinutes,
    int GroupSeconds,
    bool NotifyRecovery);
