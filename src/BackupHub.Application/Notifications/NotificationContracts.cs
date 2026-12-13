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

/// <summary>A template of the list: whether the administrator customised it.</summary>
public sealed record MessageTemplateSummaryDto(string Event, string Locale, string Kind, bool Customized, DateTimeOffset? UpdatedAt);

/// <summary>The sources of a template: the subject and the HTML for an e-mail only.</summary>
public sealed record MessageTemplateSourceDto(string? Subject, string? Html, string Text);

/// <summary>A template in force (the custom one, else the default one), its default source and the variables it may read.</summary>
public sealed record MessageTemplateDto(
    string Event,
    string Locale,
    string Kind,
    bool Customized,
    DateTimeOffset? UpdatedAt,
    MessageTemplateSourceDto Source,
    MessageTemplateSourceDto Default,
    IReadOnlyList<string> Variables);

/// <summary>A source to render on sample data, without saving it.</summary>
public sealed record MessageTemplatePreviewInput(string? Event, string? Locale, string? Kind, string? Subject, string? Html, string? Text);

/// <summary>The message the template writes from the sample data.</summary>
public sealed record MessageTemplatePreviewDto(string? Subject, string? Html, string Text);

/// <summary>
/// The notification templates of the tenant in scope (W03): one per event, language and kind of channel (<c>email</c>,
/// <c>text</c>). A change and a reset are audited, never with the source.
/// </summary>
public interface IMessageTemplateAdmin
{
    Task<IReadOnlyList<MessageTemplateSummaryDto>> ListAsync(CancellationToken cancellationToken);

    /// <returns><see cref="NotificationOutcome.NotFound"/> for an unknown event, language or kind.</returns>
    Task<NotificationResult<MessageTemplateDto>> GetAsync(string notificationEvent, string locale, string kind, CancellationToken cancellationToken);

    /// <summary>Checks the source (sizes, Liquid, a rendering on the sample data), then saves it.</summary>
    Task<NotificationResult<MessageTemplateDto>> SaveAsync(string notificationEvent, string locale, string kind, MessageTemplateInput input, Guid userId, CancellationToken cancellationToken);

    /// <summary>Back to the default template.</summary>
    Task<NotificationResult<MessageTemplateDto>> ResetAsync(string notificationEvent, string locale, string kind, Guid userId, CancellationToken cancellationToken);

    Task<NotificationResult<MessageTemplatePreviewDto>> PreviewAsync(MessageTemplatePreviewInput input, CancellationToken cancellationToken);
}

/// <summary>The notification settings of the tenant (F33, F35): the report's day, hour and time zone, the anomaly factor.</summary>
/// <param name="ReportDay"><c>monday</c> to <c>sunday</c>.</param>
public sealed record NotificationSettingsDto(string ReportDay, int ReportHour, string ReportTimeZone, int AnomalyFactor, DateTimeOffset? LastReportAt, DateTimeOffset NextReportAt);

/// <summary>An unusual backup (F35). <c>Metric</c>: <c>dataAdded</c> or <c>duration</c> (bytes or milliseconds).</summary>
public sealed record JobAnomalyDto(Guid Id, Guid JobId, string JobName, Guid RunId, Guid AgentId, string Metric, long Value, long Usual, double? Ratio, DateTimeOffset DetectedAt);

/// <summary>The weekly report (F33) and the anomalies (F35) of the tenant in scope. A change and a manual report are audited.</summary>
public interface INotificationSettingsAdmin
{
    Task<NotificationSettingsDto> GetAsync(CancellationToken cancellationToken);

    Task<NotificationResult<NotificationSettingsDto>> SaveAsync(NotificationSettingsInput input, Guid userId, CancellationToken cancellationToken);

    /// <summary>Publishes the report of the last seven days now. Refused (<c>no_report_rule</c>) when no enabled rule takes it.</summary>
    /// <returns>The number of notifications queued.</returns>
    Task<NotificationResult<int>> SendReportNowAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>The latest anomalies, newest first, of a job or of every job.</summary>
    Task<IReadOnlyList<JobAnomalyDto>> ListAnomaliesAsync(Guid? jobId, int limit, CancellationToken cancellationToken);
}
