using System.Text.Json.Serialization;

namespace BackupHub.Domain.Notifications;

/// <summary>
/// What a notification says, frozen when it is queued: the message is written when it is sent, with the brand and the
/// wording of that moment. Never a secret; the error texts are cleaned before they are written (S12). The names of the
/// first members are those of the e-mail alerts of 05c, whose queue was carried over.
/// </summary>
public sealed record NotificationModel
{
    public string? JobName { get; init; }

    public string? AgentName { get; init; }

    public Guid? JobId { get; init; }

    public Guid? RunId { get; init; }

    public DateTimeOffset? StartedAt { get; init; }

    public DateTimeOffset? FinishedAt { get; init; }

    public long? DurationMs { get; init; }

    public long? DataAddedBytes { get; init; }

    public long? TotalBytesProcessed { get; init; }

    public string? Error { get; init; }

    public DateTimeOffset? LastSuccessAt { get; init; }

    public long? LateAfterMinutes { get; init; }

    public Guid? AgentId { get; init; }

    public DateTimeOffset? LastSeenAt { get; init; }

    public DateTimeOffset? ExpiresAt { get; init; }

    public Guid? DestinationId { get; init; }

    public string? DestinationName { get; init; }

    public int? UsedPercent { get; init; }

    public int? ThresholdPercent { get; init; }

    public Guid? OperationId { get; init; }

    public int? SnapshotCount { get; init; }

    public DateTimeOffset? EffectiveAt { get; init; }

    /// <summary>For a <see cref="NotificationEvent.Recovered"/>: the event it ends (stored by name).</summary>
    [JsonConverter(typeof(JsonStringEnumConverter<NotificationEvent>))]
    public NotificationEvent? RecoveredFrom { get; init; }

    /// <summary>For an <see cref="NotificationEvent.Anomaly"/>: the unusual figure, its value and the job's usual value.</summary>
    public AnomalyMetric? AnomalyMetric { get; init; }

    public long? AnomalyValue { get; init; }

    public long? AnomalyUsual { get; init; }

    /// <summary>How many times the usual value; null when the usual value is zero.</summary>
    public double? AnomalyRatio { get; init; }

    /// <summary>For the <see cref="NotificationEvent.WeeklyReport"/>.</summary>
    public WeeklyReport? Report { get; init; }
}

public enum DeliveryStatus
{
    Pending,
    Sent,

    /// <summary>Given up: see <see cref="NotificationDelivery.LastError"/>.</summary>
    Failed,
}

/// <summary>
/// A message waiting for the dispatcher, or already sent or given up: the send log of the Notifications page. One
/// message may carry several occurrences of the same event (a burst grouped by the rule, <see cref="Items"/>).
/// </summary>
public sealed class NotificationDelivery
{
    public const int ErrorMaxLength = 512;
    public const int MaxItems = 20;

    private NotificationDelivery()
    {
    }

    public Guid Id { get; private init; }

    public Guid TenantId { get; private init; }

    /// <summary>Null once the channel is deleted; the log keeps its type and name.</summary>
    public Guid? ChannelId { get; private init; }

    public ChannelType ChannelType { get; private init; }

    public string ChannelName { get; private init; } = string.Empty;

    public Guid? RuleId { get; private init; }

    public NotificationEvent Event { get; private init; }

    public List<NotificationModel> Items { get; private set; } = [];

    /// <summary>E-mail: the addresses, frozen when queued.</summary>
    public IReadOnlyList<string> Recipients { get; private init; } = [];

    public DeliveryStatus Status { get; private set; }

    public int Attempts { get; private set; }

    public DateTimeOffset NextAttemptAt { get; private set; }

    /// <summary>Until when other occurrences may join the message (<see cref="NotificationRule.GroupSeconds"/>).</summary>
    public DateTimeOffset? GroupUntil { get; private init; }

    public string? LastError { get; private set; }

    public DateTimeOffset CreatedAt { get; private init; }

    public DateTimeOffset? SentAt { get; private set; }

    public static NotificationDelivery Queue(
        Guid id,
        NotificationChannel channel,
        Guid? ruleId,
        NotificationEvent notificationEvent,
        NotificationModel model,
        IReadOnlyList<string> recipients,
        int groupSeconds,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(channel);
        var utc = now.ToUniversalTime();
        DateTimeOffset? until = groupSeconds > 0 ? utc.AddSeconds(groupSeconds) : null;
        return new NotificationDelivery
        {
            Id = id,
            ChannelId = channel.Id,
            ChannelType = channel.Type,
            ChannelName = channel.Name,
            RuleId = ruleId,
            Event = notificationEvent,
            Items = [model],
            Recipients = recipients,
            Status = DeliveryStatus.Pending,
            NextAttemptAt = until ?? utc,
            GroupUntil = until,
            CreatedAt = utc,
        };
    }

    /// <summary>Adds an occurrence to a message still gathering its burst; false when it cannot take it.</summary>
    public bool TryJoin(NotificationModel model, DateTimeOffset now)
    {
        if (Status != DeliveryStatus.Pending || Attempts > 0 || GroupUntil is not { } until || now.ToUniversalTime() >= until || Items.Count >= MaxItems)
        {
            return false;
        }

        Items = [.. Items, model];
        return true;
    }

    public void MarkSent(DateTimeOffset now)
    {
        Status = DeliveryStatus.Sent;
        Attempts++;
        SentAt = now.ToUniversalTime();
        LastError = null;
    }

    /// <summary>One failed attempt: tried again at <paramref name="retryAt"/>, or given up when it is null.</summary>
    public void MarkAttemptFailed(string error, DateTimeOffset? retryAt)
    {
        Attempts++;
        LastError = Bound(error);
        if (retryAt is { } at)
        {
            NextAttemptAt = at.ToUniversalTime();
        }
        else
        {
            Status = DeliveryStatus.Failed;
        }
    }

    /// <summary>Given up without trying (no SMTP server, channel deleted or disabled).</summary>
    public void Abandon(string error)
    {
        Status = DeliveryStatus.Failed;
        LastError = Bound(error);
    }

    private static string Bound(string value) => value.Length <= ErrorMaxLength ? value : value[..ErrorMaxLength];
}

/// <summary>
/// A notification decided by a rule: makes it idempotent (the same occurrence is never notified twice by a rule) and
/// measures the minimal delay between two identical notifications. Forgotten with the send log.
/// </summary>
public sealed class NotificationEmission
{
    public const int KeyMaxLength = 128;

    private NotificationEmission()
    {
    }

    public Guid Id { get; private init; }

    public Guid TenantId { get; private init; }

    public Guid RuleId { get; private init; }

    public NotificationEvent Event { get; private init; }

    public string SubjectKey { get; private init; } = string.Empty;

    public string EventKey { get; private init; } = string.Empty;

    public DateTimeOffset CreatedAt { get; private init; }

    public static NotificationEmission Create(Guid id, Guid ruleId, NotificationEvent notificationEvent, string subjectKey, string eventKey, DateTimeOffset now) =>
        new()
        {
            Id = id,
            RuleId = ruleId,
            Event = notificationEvent,
            SubjectKey = subjectKey,
            EventKey = eventKey,
            CreatedAt = now.ToUniversalTime(),
        };
}

/// <summary>
/// An alert a rule reported and that is not over (a failing or late job, an offline agent, an expiring certificate, a
/// full account): the same condition is not reported again while it lasts, and its end is told when the rule asks for it.
/// </summary>
public sealed class NotificationCondition
{
    private NotificationCondition()
    {
    }

    public Guid Id { get; private init; }

    public Guid TenantId { get; private init; }

    public Guid RuleId { get; private init; }

    public NotificationEvent Event { get; private init; }

    public string SubjectKey { get; private init; } = string.Empty;

    public DateTimeOffset OpenedAt { get; private init; }

    public static NotificationCondition Open(Guid id, Guid ruleId, NotificationEvent notificationEvent, string subjectKey, DateTimeOffset now) =>
        new()
        {
            Id = id,
            RuleId = ruleId,
            Event = notificationEvent,
            SubjectKey = subjectKey,
            OpenedAt = now.ToUniversalTime(),
        };
}

/// <summary>The subject keys shared by the publishers and the sweeps.</summary>
public static class SubjectKeys
{
    public static string Job(Guid id) => $"job:{id:N}";

    public static string Agent(Guid id) => $"agent:{id:N}";

    public static string Certificate(Guid id) => $"certificate:{id:N}";

    public static string Destination(Guid id) => $"destination:{id:N}";

    public static string Repository(Guid id) => $"repository:{id:N}";
}
