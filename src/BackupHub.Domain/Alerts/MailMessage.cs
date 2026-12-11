namespace BackupHub.Domain.Alerts;

public enum MailKind
{
    RunFailed,
    RunSucceeded,

    /// <summary>A scheduled job has had no success for too long.</summary>
    JobLate,

    /// <summary>The first success after a <see cref="JobLate"/> alert.</summary>
    JobRecovered,

    /// <summary>The test message of Administration > E-mail.</summary>
    Test,
}

public enum MailStatus
{
    Pending,
    Sent,

    /// <summary>Given up: see <see cref="MailMessage.LastError"/>.</summary>
    Failed,
}

/// <summary>What an alert says, frozen when it is queued: the mail is written when it is sent, with the brand of that moment.</summary>
public sealed record MailModel(
    string? JobName,
    string? AgentName,
    Guid? JobId,
    Guid? RunId,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt,
    long? DurationMs,
    long? DataAddedBytes,
    long? TotalBytesProcessed,
    string? Error,
    DateTimeOffset? LastSuccessAt,
    long? LateAfterMinutes);

/// <summary>
/// An e-mail waiting for the dispatcher, or already sent or given up (F36: persistent queue with retries, failures
/// visible in the UI). <see cref="DedupKey"/> makes the queueing idempotent: a replayed event queues nothing twice.
/// </summary>
public sealed class MailMessage
{
    public const int ErrorMaxLength = 512;
    public const int KeyMaxLength = 96;

    private MailMessage()
    {
    }

    public Guid Id { get; private init; }

    public Guid TenantId { get; private init; }

    public MailKind Kind { get; private init; }

    public string DedupKey { get; private init; } = string.Empty;

    public IReadOnlyList<string> Recipients { get; private init; } = [];

    public MailModel Model { get; private init; } = new(null, null, null, null, null, null, null, null, null, null, null, null);

    public MailStatus Status { get; private set; }

    public int Attempts { get; private set; }

    public DateTimeOffset NextAttemptAt { get; private set; }

    public string? LastError { get; private set; }

    public DateTimeOffset CreatedAt { get; private init; }

    public DateTimeOffset? SentAt { get; private set; }

    public static MailMessage Queue(Guid id, MailKind kind, string dedupKey, IReadOnlyList<string> recipients, MailModel model, DateTimeOffset now) =>
        new()
        {
            Id = id,
            Kind = kind,
            DedupKey = dedupKey,
            Recipients = recipients,
            Model = model,
            Status = MailStatus.Pending,
            NextAttemptAt = now.ToUniversalTime(),
            CreatedAt = now.ToUniversalTime(),
        };

    public void MarkSent(DateTimeOffset now)
    {
        Status = MailStatus.Sent;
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
            Status = MailStatus.Failed;
        }
    }

    /// <summary>Given up without trying (no SMTP server configured).</summary>
    public void Abandon(string error)
    {
        Status = MailStatus.Failed;
        LastError = Bound(error);
    }

    private static string Bound(string value) => value.Length <= ErrorMaxLength ? value : value[..ErrorMaxLength];
}
