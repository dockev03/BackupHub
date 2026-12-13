using BackupHub.Application.Audit;
using BackupHub.Application.Notifications;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Notifications;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BackupHub.Infrastructure.Notifications;

/// <summary>
/// The notification templates of the tenant in scope (W03). Only the customised ones are stored; a source is saved after
/// it rendered on the sample data in <see cref="TemplateSandbox"/>. The audit log names the template, never its source.
/// </summary>
internal sealed class EfMessageTemplateAdmin(
    BackupHubDbContext db,
    NotificationRenderer renderer,
    IAuditLog audit,
    TimeProvider timeProvider) : IMessageTemplateAdmin
{
    /// <summary>What a template may read (<see cref="MailView"/>), for the editor.</summary>
    public static IReadOnlyList<string> Variables { get; } =
    [
        "productName", "lang", "event", "severity", "statusLabel", "statusColor", "accent", "accentForeground",
        "subject", "title", "intro", "count", "channel", "link", "linkLabel", "footer", "supportEmail",
        "rows[].label", "rows[].value",
        "items[].job", "items[].agent", "items[].destination", "items[].started", "items[].finished", "items[].duration",
        "items[].added", "items[].processed", "items[].error", "items[].lastSuccess", "items[].lateAfter", "items[].lastSeen",
        "items[].expires", "items[].usedPercent", "items[].thresholdPercent", "items[].snapshots", "items[].effectiveAt",
        "items[].recoveredFrom", "items[].metric", "items[].value", "items[].usual", "items[].ratio",
    ];

    public async Task<IReadOnlyList<MessageTemplateSummaryDto>> ListAsync(CancellationToken cancellationToken)
    {
        var custom = await db.MessageTemplates.AsNoTracking().ToListAsync(cancellationToken);
        var list = new List<MessageTemplateSummaryDto>();
        foreach (var notificationEvent in MessageTemplate.Events)
        {
            foreach (var locale in MessageTemplate.Locales)
            {
                foreach (var kind in Enum.GetValues<TemplateKind>())
                {
                    var saved = custom.SingleOrDefault(t => t.Event == notificationEvent && t.Locale == locale && t.Kind == kind);
                    list.Add(new MessageTemplateSummaryDto(NotificationEvents.Name(notificationEvent), locale, MessageTemplate.KindName(kind), saved is not null, saved?.UpdatedAt));
                }
            }
        }

        return list;
    }

    public async Task<NotificationResult<MessageTemplateDto>> GetAsync(string notificationEvent, string locale, string kind, CancellationToken cancellationToken)
    {
        if (!TryKey(notificationEvent, locale, kind, out var key))
        {
            return new NotificationResult<MessageTemplateDto>(NotificationOutcome.NotFound);
        }

        var saved = await FindAsync(key, tracked: false, cancellationToken);
        return new NotificationResult<MessageTemplateDto>(NotificationOutcome.Done, ToDto(key, saved));
    }

    public async Task<NotificationResult<MessageTemplateDto>> SaveAsync(string notificationEvent, string locale, string kind, MessageTemplateInput input, Guid userId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!TryKey(notificationEvent, locale, kind, out var key))
        {
            return new NotificationResult<MessageTemplateDto>(NotificationOutcome.NotFound);
        }

        if (!MessageTemplate.TryValidate(key.Kind, input, out var valid, out var errors))
        {
            return new NotificationResult<MessageTemplateDto>(NotificationOutcome.Invalid, Errors: errors);
        }

        var (_, renderErrors) = await renderer.PreviewAsync(key.Event, key.Locale, key.Kind, valid!, cancellationToken);
        if (renderErrors is not null)
        {
            return new NotificationResult<MessageTemplateDto>(NotificationOutcome.Invalid, Errors: renderErrors);
        }

        var now = timeProvider.GetUtcNow();
        var saved = await FindAsync(key, tracked: true, cancellationToken);
        if (saved is null)
        {
            saved = MessageTemplate.Create(Guid.CreateVersion7(now), key.Event, key.Locale, key.Kind, valid!, now);
            db.MessageTemplates.Add(saved);
        }
        else
        {
            saved.Apply(valid!, now);
        }

        await db.SaveChangesAsync(cancellationToken);
        await AuditAsync(AuditAction.NotificationTemplateUpdated, userId, key);
        return new NotificationResult<MessageTemplateDto>(NotificationOutcome.Done, ToDto(key, saved));
    }

    public async Task<NotificationResult<MessageTemplateDto>> ResetAsync(string notificationEvent, string locale, string kind, Guid userId, CancellationToken cancellationToken)
    {
        if (!TryKey(notificationEvent, locale, kind, out var key))
        {
            return new NotificationResult<MessageTemplateDto>(NotificationOutcome.NotFound);
        }

        var saved = await FindAsync(key, tracked: true, cancellationToken);
        if (saved is not null)
        {
            db.MessageTemplates.Remove(saved);
            await db.SaveChangesAsync(cancellationToken);
        }

        await AuditAsync(AuditAction.NotificationTemplateReset, userId, key);
        return new NotificationResult<MessageTemplateDto>(NotificationOutcome.Done, ToDto(key, null));
    }

    public async Task<NotificationResult<MessageTemplatePreviewDto>> PreviewAsync(MessageTemplatePreviewInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!TryKey(input.Event, input.Locale, input.Kind, out var key))
        {
            return new NotificationResult<MessageTemplatePreviewDto>(
                NotificationOutcome.Invalid,
                Errors: new Dictionary<string, string[]>(StringComparer.Ordinal) { ["template"] = ["Unknown event, language or kind."] });
        }

        if (!MessageTemplate.TryValidate(key.Kind, new MessageTemplateInput(input.Subject, input.Html, input.Text), out var valid, out var errors))
        {
            return new NotificationResult<MessageTemplatePreviewDto>(NotificationOutcome.Invalid, Errors: errors);
        }

        var (rendered, renderErrors) = await renderer.PreviewAsync(key.Event, key.Locale, key.Kind, valid!, cancellationToken);
        return renderErrors is not null
            ? new NotificationResult<MessageTemplatePreviewDto>(NotificationOutcome.Invalid, Errors: renderErrors)
            : new NotificationResult<MessageTemplatePreviewDto>(NotificationOutcome.Done, new MessageTemplatePreviewDto(rendered!.Subject, rendered.Html, rendered.Text));
    }

    private Task<MessageTemplate?> FindAsync(TemplateKey key, bool tracked, CancellationToken cancellationToken)
    {
        var templates = tracked ? db.MessageTemplates : db.MessageTemplates.AsNoTracking();
        return templates.SingleOrDefaultAsync(t => t.Event == key.Event && t.Locale == key.Locale && t.Kind == key.Kind, cancellationToken);
    }

    private static MessageTemplateDto ToDto(TemplateKey key, MessageTemplate? saved)
    {
        var defaults = NotificationRenderer.DefaultSource(key.Kind);
        var source = saved is null ? defaults : new ValidTemplate(saved.Subject, saved.Html, saved.Text);
        return new MessageTemplateDto(
            NotificationEvents.Name(key.Event),
            key.Locale,
            MessageTemplate.KindName(key.Kind),
            saved is not null,
            saved?.UpdatedAt,
            new MessageTemplateSourceDto(source.Subject, source.Html, source.Text),
            new MessageTemplateSourceDto(defaults.Subject, defaults.Html, defaults.Text),
            Variables);
    }

    private static bool TryKey(string? notificationEvent, string? locale, string? kind, out TemplateKey key)
    {
        key = default;
        if (!NotificationEvents.TryParse(notificationEvent, out var parsedEvent) || !MessageTemplate.IsLocale(locale) || !MessageTemplate.TryParseKind(kind, out var parsedKind))
        {
            return false;
        }

        key = new TemplateKey(parsedEvent, locale!, parsedKind);
        return true;
    }

    private Task AuditAsync(AuditAction action, Guid userId, TemplateKey key) => audit.WriteAsync(
        new AuditEvent(action, true)
        {
            UserId = userId,
            Target = $"{NotificationEvents.Name(key.Event)}/{key.Locale}/{MessageTemplate.KindName(key.Kind)}",
            Details = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["event"] = NotificationEvents.Name(key.Event),
                ["locale"] = key.Locale,
                ["kind"] = MessageTemplate.KindName(key.Kind),
            },
        },
        CancellationToken.None);

    private readonly record struct TemplateKey(NotificationEvent Event, string Locale, TemplateKind Kind);
}
