using System.Security.Cryptography;
using BackupHub.Application.Alerts;
using BackupHub.Application.Tenants;
using BackupHub.Domain.Alerts;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BackupHub.Infrastructure.Alerts;

/// <summary>
/// Sends the due mails of the tenant in scope, one by one, saving after each so that a crash never sends a mail twice.
/// A failure is tried again after the next delay of <see cref="AlertsOptions.RetryDelays"/>; a refusal that cannot
/// change, or the last attempt, gives the mail up with its error, visible in Administration > E-mail.
/// </summary>
internal sealed partial class EfMailOutbox(
    BackupHubDbContext db,
    ITenantDataProtector protector,
    IMailTransport transport,
    IMailRenderer renderer,
    IOptions<AlertsOptions> options,
    ILogger<EfMailOutbox> logger) : IMailOutbox
{
    public async Task<int> DispatchAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        try
        {
            var due = await db.MailMessages
                .Where(m => m.Status == MailStatus.Pending && m.NextAttemptAt <= now)
                .OrderBy(m => m.NextAttemptAt).ThenBy(m => m.Id)
                .Take(settings.BatchSize)
                .ToListAsync(cancellationToken);
            await ForgetOldAsync(now, settings, cancellationToken);
            if (due.Count == 0)
            {
                return 0;
            }

            SmtpConnection? connection;
            try
            {
                connection = await EmailConnection.LoadAsync(db, protector, cancellationToken);
            }
            catch (CryptographicException)
            {
                connection = null;
            }

            if (connection is null)
            {
                // No server to send with: a mail sent days after the event would only mislead.
                foreach (var mail in due)
                {
                    mail.Abandon("smtp_not_configured");
                }

                await db.SaveChangesAsync(cancellationToken);
                return 0;
            }

            var sent = 0;
            foreach (var mail in due)
            {
                if (await TrySendAsync(mail, connection, now, settings, cancellationToken))
                {
                    sent++;
                }

                await db.SaveChangesAsync(cancellationToken);
            }

            return sent;
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    private async Task<bool> TrySendAsync(MailMessage mail, SmtpConnection connection, DateTimeOffset now, AlertsOptions settings, CancellationToken cancellationToken)
    {
        try
        {
            var outgoing = await renderer.RenderAsync(mail.Kind, mail.Model, mail.Recipients, cancellationToken);
            await transport.SendAsync(connection, outgoing, cancellationToken);
            mail.MarkSent(now);
            return true;
        }
        catch (MailSendException exception)
        {
            var attemptsAfter = mail.Attempts + 1;
            var retry = !exception.Permanent && attemptsAfter <= settings.Delays.Count;
            mail.MarkAttemptFailed(exception.Message, retry ? now + settings.Delays[attemptsAfter - 1] : null);
            LogFailed(logger, mail.Id, mail.Kind, attemptsAfter, retry);
            return false;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A mail that cannot even be written (template, data) will not be better next time.
            mail.MarkAttemptFailed("render_failed", null);
            LogRenderFailed(logger, mail.Id, mail.Kind, exception.GetType().Name + ": " + exception.Message);
            return false;
        }
    }

    private Task<int> ForgetOldAsync(DateTimeOffset now, AlertsOptions settings, CancellationToken cancellationToken)
    {
        var cutoff = now - settings.HistoryRetention;
        return db.MailMessages.Where(m => m.Status != MailStatus.Pending && m.CreatedAt < cutoff).ExecuteDeleteAsync(cancellationToken);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Mail {MailId} ({Kind}) not sent, attempt {Attempt}; will retry: {WillRetry}")]
    private static partial void LogFailed(ILogger logger, Guid mailId, MailKind kind, int attempt, bool willRetry);

    [LoggerMessage(Level = LogLevel.Error, Message = "Mail {MailId} ({Kind}) could not be written: {ExceptionType}")]
    private static partial void LogRenderFailed(ILogger logger, Guid mailId, MailKind kind, string exceptionType);
}
