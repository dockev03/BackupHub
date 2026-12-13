using BackupHub.Domain.Alerts;
using BackupHub.Domain.Notifications;

namespace BackupHub.Application.Alerts;

/// <summary>The e-mail alerts of a job as the API shows them.</summary>
public sealed record JobAlertsDto(bool OnFailure, bool OnSuccess, bool OnLate, IReadOnlyList<string> Recipients, int? LateAfterHours);

/// <summary>The SMTP server as the API shows it: never the password, only whether there is one.</summary>
/// <param name="Security"><c>none</c>, <c>startTls</c> or <c>sslOnConnect</c>.</param>
public sealed record EmailSettingsDto(
    bool Configured,
    string Host,
    int Port,
    string Security,
    string? Username,
    bool HasPassword,
    string FromAddress,
    string? FromName);

/// <param name="Password">Absent: the current one is kept (unless <paramref name="ClearPassword"/>).</param>
public sealed record EmailSettingsInput(
    string? Host,
    int? Port,
    string? Security,
    string? Username,
    string? Password,
    bool? ClearPassword,
    string? FromAddress,
    string? FromName);

public sealed record EmailSettingsResult(EmailSettingsDto? Settings, IReadOnlyDictionary<string, string[]>? Errors = null)
{
    public bool Succeeded => Settings is not null;
}

/// <summary>Outcome of the test message. <c>Error</c> is a short text from the SMTP exchange, never the password.</summary>
public sealed record EmailTestResult(bool Sent, string? Code, string? Error);

/// <summary>An entry of the send queue as the API shows it (Administration > E-mail).</summary>
public sealed record MailMessageDto(
    Guid Id,
    string Kind,
    string Status,
    IReadOnlyList<string> Recipients,
    string? JobName,
    int Attempts,
    string? LastError,
    DateTimeOffset CreatedAt,
    DateTimeOffset? SentAt,
    DateTimeOffset NextAttemptAt);

/// <summary>SMTP server configuration of the tenant in scope (F36). Every change and every test is audited.</summary>
public interface IEmailAdmin
{
    Task<EmailSettingsDto> GetAsync(CancellationToken cancellationToken);

    Task<EmailSettingsResult> SaveAsync(EmailSettingsInput input, Guid userId, CancellationToken cancellationToken);

    /// <summary>Sends a test message straight away (not queued), so the administrator sees the server's answer.</summary>
    Task<EmailTestResult> SendTestAsync(string? recipient, Guid userId, CancellationToken cancellationToken);

    /// <summary>The latest entries of the queue, newest first, failures included.</summary>
    Task<IReadOnlyList<MailMessageDto>> ListOutboxAsync(int limit, CancellationToken cancellationToken);
}

/// <summary>The connection to an SMTP server, decrypted. Never logged nor returned by an API.</summary>
public sealed record SmtpConnection(
    string Host,
    int Port,
    SmtpSecurity Security,
    string? Username,
    string? Password,
    string FromAddress,
    string? FromName)
{
    public sealed override string ToString() => $"SmtpConnection {{ Host = {Host}, Port = {Port}, *** }}";
}

/// <summary>A message ready to send.</summary>
public sealed record OutgoingMail(IReadOnlyList<string> To, string Subject, string Html, string Text);

/// <summary>The send failed. <see cref="Permanent"/>: asking again cannot help (a refused address, a bad sign-in).</summary>
public sealed class MailSendException(string message, bool permanent, Exception? inner = null) : Exception(message, inner)
{
    public bool Permanent { get; } = permanent;
}

/// <summary>Port to the SMTP library (MailKit in the infrastructure).</summary>
public interface IMailTransport
{
    /// <exception cref="MailSendException">The message was not accepted.</exception>
    Task SendAsync(SmtpConnection connection, OutgoingMail mail, CancellationToken cancellationToken);
}

/// <summary>Writes a notification as an e-mail in the brand and the language of the instance (Fluid, HTML and plain text).</summary>
public interface IMailRenderer
{
    /// <param name="items">One occurrence, or the occurrences of a burst grouped in one message.</param>
    Task<OutgoingMail> RenderAsync(NotificationEvent notificationEvent, IReadOnlyList<NotificationModel> items, IReadOnlyList<string> recipients, CancellationToken cancellationToken);
}

/// <summary>
/// Turns the runs of the tenant in scope into notifications (F36, phase 08): the end of a run, and a scheduled job left
/// too long without success. Idempotent: the same event is notified once by a rule.
/// </summary>
public interface IRunAlerts
{
    /// <summary>A run ended: publishes the failure or the success, and the recovery of what it ends.</summary>
    Task OnRunEndedAsync(Guid runId, CancellationToken cancellationToken);

    /// <summary>
    /// Publishes the lateness, once, of every enabled scheduled job without success for too long. Independent of the
    /// agents: it works from the server's own clock and records.
    /// </summary>
    /// <returns>The number of notifications the lateness gave (a job no rule watches is still marked late).</returns>
    Task<int> SweepLateJobsAsync(DateTimeOffset now, CancellationToken cancellationToken);
}

/// <summary>The alert thresholds in force: the tenant's, or the server's defaults.</summary>
public sealed record AlertThresholdsDto(int QuotaWarningPercent, int LateFactor, int DefaultQuotaWarningPercent, int DefaultLateFactor);

/// <param name="QuotaWarningPercent">Absent: back to the server's default.</param>
public sealed record AlertThresholdsInput(int? QuotaWarningPercent, int? LateFactor);

public sealed record AlertThresholdsResult(AlertThresholdsDto? Thresholds, IReadOnlyDictionary<string, string[]>? Errors = null)
{
    public bool Succeeded => Thresholds is not null;
}

/// <summary>Alert thresholds of the tenant in scope (Settings > Alert thresholds).</summary>
public interface IAlertThresholds
{
    Task<AlertThresholdsDto> GetAsync(CancellationToken cancellationToken);

    Task<AlertThresholdsResult> SaveAsync(AlertThresholdsInput input, Guid userId, CancellationToken cancellationToken);
}
