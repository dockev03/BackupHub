using BackupHub.Domain.Notifications;

namespace BackupHub.Application.Notifications;

/// <summary>A channel as the API shows it: never the URL nor the token, only whether there is one and the URL's host.</summary>
public sealed record NotificationChannelDto(
    Guid Id,
    string Type,
    string Name,
    bool Enabled,
    bool IsDefault,
    IReadOnlyList<string> Recipients,
    string? ChatId,
    bool HasUrl,
    string? UrlHost,
    bool HasToken,
    int RuleCount,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record RuleFilterDto(IReadOnlyList<Guid> AgentIds, IReadOnlyList<Guid> GroupIds, IReadOnlyList<Guid> JobIds);

/// <param name="OwnerJobId">Set for the rules of a job's e-mail alerts (F36): changed with the job only.</param>
public sealed record NotificationRuleDto(
    Guid Id,
    string Name,
    string Event,
    Guid ChannelId,
    bool Enabled,
    RuleFilterDto Filter,
    IReadOnlyList<string> Recipients,
    int? Threshold,
    int CooldownMinutes,
    int GroupSeconds,
    bool NotifyRecovery,
    Guid? OwnerJobId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public static NotificationRuleDto From(NotificationRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        return new NotificationRuleDto(
            rule.Id,
            rule.Name,
            NotificationEvents.Name(rule.Event),
            rule.ChannelId,
            rule.Enabled,
            new RuleFilterDto(rule.Filter.AgentIds, rule.Filter.GroupIds, rule.Filter.JobIds),
            rule.Recipients,
            rule.Threshold,
            rule.CooldownMinutes,
            rule.GroupSeconds,
            rule.NotifyRecovery,
            rule.OwnerJobId,
            rule.CreatedAt,
            rule.UpdatedAt);
    }
}

/// <summary>An entry of the send log. <c>Subjects</c>: the names of the jobs, agents or destinations it is about.</summary>
public sealed record NotificationDeliveryDto(
    Guid Id,
    Guid? ChannelId,
    string ChannelType,
    string ChannelName,
    Guid? RuleId,
    string Event,
    IReadOnlyList<string> Subjects,
    IReadOnlyList<string> Recipients,
    string Status,
    int Attempts,
    string? LastError,
    DateTimeOffset CreatedAt,
    DateTimeOffset? SentAt,
    DateTimeOffset NextAttemptAt);

public enum NotificationOutcome
{
    Done,
    NotFound,
    Invalid,

    /// <summary>Refused as it stands: see the result's code.</summary>
    Conflict,
}

public sealed record NotificationResult<T>(NotificationOutcome Outcome, T? Value = default, IReadOnlyDictionary<string, string[]>? Errors = null, string? Code = null);

/// <summary>Outcome of « Send a test ». <c>Code</c> and <c>Error</c> are short texts, never a URL nor a token.</summary>
public sealed record ChannelTestResult(bool Sent, string? Code, string? Error);

/// <summary>Channels, rules and send log of the tenant in scope (phase 08). Every change and every test is audited.</summary>
public interface INotificationAdmin
{
    Task<IReadOnlyList<NotificationChannelDto>> ListChannelsAsync(CancellationToken cancellationToken);

    Task<NotificationResult<NotificationChannelDto>> CreateChannelAsync(NotificationChannelInput input, Guid userId, CancellationToken cancellationToken);

    Task<NotificationResult<NotificationChannelDto>> UpdateChannelAsync(Guid channelId, NotificationChannelInput input, Guid userId, CancellationToken cancellationToken);

    /// <summary>Refused (<c>channel_in_use</c>, <c>channel_default</c>) while a rule uses it, or for the default e-mail channel.</summary>
    Task<NotificationResult<bool>> DeleteChannelAsync(Guid channelId, Guid userId, CancellationToken cancellationToken);

    /// <summary>Sends a test straight away (not queued), so that the administrator sees the answer.</summary>
    Task<NotificationResult<ChannelTestResult>> TestChannelAsync(Guid channelId, Guid userId, CancellationToken cancellationToken);

    Task<IReadOnlyList<NotificationRuleDto>> ListRulesAsync(CancellationToken cancellationToken);

    Task<NotificationResult<NotificationRuleDto>> CreateRuleAsync(NotificationRuleInput input, Guid userId, CancellationToken cancellationToken);

    /// <summary>Refused (<c>rule_owned_by_job</c>) for the rules of a job's e-mail alerts.</summary>
    Task<NotificationResult<NotificationRuleDto>> UpdateRuleAsync(Guid ruleId, NotificationRuleInput input, Guid userId, CancellationToken cancellationToken);

    Task<NotificationResult<bool>> DeleteRuleAsync(Guid ruleId, Guid userId, CancellationToken cancellationToken);

    /// <summary>The latest messages, newest first, failures included.</summary>
    Task<IReadOnlyList<NotificationDeliveryDto>> ListDeliveriesAsync(int limit, CancellationToken cancellationToken);
}

/// <summary>
/// The notification engine of the tenant in scope: matches an occurrence against the rules, applies the anti-burst
/// settings and queues the messages. Never sends: the dispatcher does.
/// </summary>
public interface INotificationEvents
{
    /// <returns>The number of rules that notified it.</returns>
    Task<int> PublishAsync(NotificationOccurrence occurrence, CancellationToken cancellationToken);
}

/// <summary>Sends the queued notifications of the tenant in scope.</summary>
public interface INotificationOutbox
{
    /// <returns>The number of messages sent.</returns>
    Task<int> DispatchAsync(DateTimeOffset now, CancellationToken cancellationToken);
}
