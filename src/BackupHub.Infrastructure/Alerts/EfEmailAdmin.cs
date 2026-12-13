using System.Globalization;
using System.Security.Cryptography;
using BackupHub.Application.Alerts;
using BackupHub.Application.Audit;
using BackupHub.Application.Tenants;
using BackupHub.Domain.Alerts;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Notifications;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BackupHub.Infrastructure.Alerts;

/// <summary>SMTP configuration of the tenant in scope. The password is encrypted for the tenant and never read back.</summary>
internal sealed class EfEmailAdmin(
    BackupHubDbContext db,
    ITenantContext tenant,
    ITenantDataProtector protector,
    IMailTransport transport,
    IMailRenderer renderer,
    IAuditLog audit,
    TimeProvider timeProvider) : IEmailAdmin
{
    public async Task<EmailSettingsDto> GetAsync(CancellationToken cancellationToken) =>
        ToDto(await db.EmailSettings.AsNoTracking().SingleOrDefaultAsync(cancellationToken));

    public async Task<EmailSettingsResult> SaveAsync(EmailSettingsInput input, Guid userId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var port = input.Port ?? 0;
        var valid = EmailSettings.TryValidate(input.Host, port, input.Username, input.FromAddress, input.FromName, out var errors);
        if (!TryParseSecurity(input.Security, out var security))
        {
            errors["security"] = ["none, startTls or sslOnConnect."];
            valid = false;
        }

        if (!valid)
        {
            return new EmailSettingsResult(null, errors);
        }

        if (input.Password is { Length: > 1024 } || input.Password?.Any(char.IsControl) == true)
        {
            return new EmailSettingsResult(null, new Dictionary<string, string[]> { ["password"] = ["At most 1024 characters, without control characters."] });
        }

        var settings = await db.EmailSettings.SingleOrDefaultAsync(cancellationToken);
        var isNew = settings is null;
        settings ??= EmailSettings.Create(tenant.TenantId);
        var passwordChanged = !string.IsNullOrEmpty(input.Password) || input.ClearPassword == true;
        settings.Apply(
            input.Host!,
            port,
            security,
            input.Username,
            string.IsNullOrEmpty(input.Password) ? null : protector.Protect(EmailConnection.PasswordPurpose, input.Password),
            input.ClearPassword == true,
            input.FromAddress!,
            input.FromName,
            timeProvider.GetUtcNow());
        if (isNew)
        {
            db.EmailSettings.Add(settings);
        }

        await db.SaveChangesAsync(cancellationToken);
        await audit.WriteAsync(
            new AuditEvent(AuditAction.EmailSettingsUpdated, true)
            {
                UserId = userId,
                Target = settings.Host,
                Details = new Dictionary<string, string>
                {
                    ["host"] = settings.Host,
                    ["port"] = settings.Port.ToString(CultureInfo.InvariantCulture),
                    ["passwordChanged"] = passwordChanged ? "true" : "false",
                },
            },
            CancellationToken.None);
        return new EmailSettingsResult(ToDto(settings));
    }

    public async Task<EmailTestResult> SendTestAsync(string? recipient, Guid userId, CancellationToken cancellationToken)
    {
        var to = recipient?.Trim();
        if (!JobAlerts.IsAddress(to))
        {
            return new EmailTestResult(false, "invalid_recipient", null);
        }

        EmailTestResult result;
        try
        {
            var connection = await EmailConnection.LoadAsync(db, protector, cancellationToken);
            if (connection is null)
            {
                result = new EmailTestResult(false, "not_configured", null);
            }
            else
            {
                var mail = await renderer.RenderAsync(NotificationEvent.Test, [new NotificationModel()], [to!], cancellationToken);
                await transport.SendAsync(connection, mail, cancellationToken);
                result = new EmailTestResult(true, null, null);
            }
        }
        catch (MailSendException exception)
        {
            result = new EmailTestResult(false, "send_failed", exception.Message);
        }
        catch (CryptographicException)
        {
            result = new EmailTestResult(false, "keys_lost", null);
        }

        await audit.WriteAsync(
            new AuditEvent(AuditAction.EmailTestSent, result.Sent)
            {
                UserId = userId,
                Details = result.Code is null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["code"] = result.Code },
            },
            CancellationToken.None);
        return result;
    }

    public async Task<IReadOnlyList<MailMessageDto>> ListOutboxAsync(int limit, CancellationToken cancellationToken)
    {
        var mails = await db.NotificationDeliveries.AsNoTracking()
            .Where(d => d.ChannelType == ChannelType.Email)
            .OrderByDescending(d => d.CreatedAt).ThenByDescending(d => d.Id)
            .Take(Math.Clamp(limit, 1, 200))
            .ToListAsync(cancellationToken);
        return
        [
            .. mails.Select(m => new MailMessageDto(
                m.Id,
                KindName(m.Event),
                StatusName(m.Status),
                m.Recipients,
                m.Items.Count > 0 ? m.Items[0].JobName : null,
                m.Attempts,
                m.LastError,
                m.CreatedAt,
                m.SentAt,
                m.NextAttemptAt)),
        ];
    }

    /// <summary>The kinds of the 05c log are kept; a recovery keeps its name of then.</summary>
    internal static string KindName(NotificationEvent kind) =>
        kind == NotificationEvent.Recovered ? "jobRecovered" : NotificationEvents.Name(kind);

    internal static string StatusName(DeliveryStatus status) => status switch
    {
        DeliveryStatus.Pending => "pending",
        DeliveryStatus.Sent => "sent",
        _ => "failed",
    };

    private static bool TryParseSecurity(string? value, out SmtpSecurity security)
    {
        security = SmtpSecurity.StartTls;
        switch (value)
        {
            case "none":
                security = SmtpSecurity.None;
                return true;
            case "startTls" or null:
                return true;
            case "sslOnConnect":
                security = SmtpSecurity.SslOnConnect;
                return true;
            default:
                return false;
        }
    }

    private static EmailSettingsDto ToDto(EmailSettings? settings) => settings is null
        ? new EmailSettingsDto(false, string.Empty, 587, "startTls", null, false, string.Empty, null)
        : new EmailSettingsDto(
            true,
            settings.Host,
            settings.Port,
            settings.Security switch { SmtpSecurity.None => "none", SmtpSecurity.SslOnConnect => "sslOnConnect", _ => "startTls" },
            settings.Username,
            settings.PasswordProtected is not null,
            settings.FromAddress,
            settings.FromName);
}
