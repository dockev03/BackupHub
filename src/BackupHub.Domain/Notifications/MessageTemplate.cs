namespace BackupHub.Domain.Notifications;

/// <summary>What a template writes: an e-mail (subject, HTML, plain text) or the text of a chat message.</summary>
public enum TemplateKind
{
    /// <summary>The e-mail channel: subject, HTML body and plain-text body.</summary>
    Email,

    /// <summary>Discord, Slack, Telegram and ntfy: one plain text.</summary>
    Text,
}

/// <summary>A template as received from the API. Absent fields of the other kind must stay absent.</summary>
public sealed record MessageTemplateInput(string? Subject, string? Html, string? Text);

/// <summary>A template that passed <see cref="MessageTemplate.TryValidate"/>: sizes and fields of its kind.</summary>
public sealed record ValidTemplate(string? Subject, string? Html, string Text);

/// <summary>
/// A notification template written by an administrator (W03): Liquid source for one event, one language and one kind of
/// channel. Only the customised templates are stored; without one, the default template of the server applies. The
/// Liquid itself is checked by the infrastructure (Fluid), which also renders it in isolation (S13).
/// </summary>
public sealed class MessageTemplate
{
    public const int SubjectMaxLength = 500;
    public const int HtmlMaxLength = 64 * 1024;
    public const int TextMaxLength = 16 * 1024;

    /// <summary>The languages of the templates, as the brand's default locale names them.</summary>
    public static IReadOnlyList<string> Locales { get; } = ["fr", "en"];

    /// <summary>Every event has its templates, the test message included.</summary>
    public static IReadOnlyList<NotificationEvent> Events { get; } = Enum.GetValues<NotificationEvent>();

    private MessageTemplate()
    {
    }

    public Guid Id { get; private init; }

    public Guid TenantId { get; private init; }

    public NotificationEvent Event { get; private init; }

    /// <summary><c>fr</c> or <c>en</c>.</summary>
    public string Locale { get; private init; } = "fr";

    public TemplateKind Kind { get; private init; }

    /// <summary>E-mail only.</summary>
    public string? Subject { get; private set; }

    /// <summary>E-mail only.</summary>
    public string? Html { get; private set; }

    /// <summary>The plain-text body of an e-mail, or the chat message.</summary>
    public string Text { get; private set; } = string.Empty;

    public DateTimeOffset UpdatedAt { get; private set; }

    public static MessageTemplate Create(Guid id, NotificationEvent notificationEvent, string locale, TemplateKind kind, ValidTemplate template, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(template);
        if (!IsLocale(locale))
        {
            throw new ArgumentOutOfRangeException(nameof(locale), locale, "Unknown template language.");
        }

        var created = new MessageTemplate { Id = id, Event = notificationEvent, Locale = locale, Kind = kind };
        created.Apply(template, now);
        return created;
    }

    public void Apply(ValidTemplate template, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(template);
        Subject = template.Subject;
        Html = template.Html;
        Text = template.Text;
        UpdatedAt = now.ToUniversalTime();
    }

    public static bool IsLocale(string? locale) => locale is not null && Locales.Contains(locale, StringComparer.Ordinal);

    public static string KindName(TemplateKind kind) => kind == TemplateKind.Email ? "email" : "text";

    public static bool TryParseKind(string? name, out TemplateKind kind)
    {
        switch (name)
        {
            case "email":
                kind = TemplateKind.Email;
                return true;
            case "text":
                kind = TemplateKind.Text;
                return true;
            default:
                kind = default;
                return false;
        }
    }

    /// <summary>
    /// The fields of the kind, non-blank and within their sizes; the fields of the other kind absent. A subject is one line.
    /// </summary>
    public static bool TryValidate(TemplateKind kind, MessageTemplateInput input, out ValidTemplate? template, out Dictionary<string, string[]> errors)
    {
        ArgumentNullException.ThrowIfNull(input);
        var found = new Dictionary<string, string[]>(StringComparer.Ordinal);
        errors = found;
        template = null;

        void Required(string field, string? value, int maxLength)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                found[field] = ["Required."];
            }
            else if (value.Length > maxLength)
            {
                found[field] = [$"At most {maxLength} characters."];
            }
        }

        if (kind == TemplateKind.Email)
        {
            Required("subject", input.Subject, SubjectMaxLength);
            if (input.Subject is { } subject && (subject.Contains('\n', StringComparison.Ordinal) || subject.Contains('\r', StringComparison.Ordinal)))
            {
                errors["subject"] = ["One line only."];
            }

            Required("html", input.Html, HtmlMaxLength);
        }
        else
        {
            if (input.Subject is not null)
            {
                errors["subject"] = ["A chat message has no subject."];
            }

            if (input.Html is not null)
            {
                errors["html"] = ["A chat message has no HTML."];
            }
        }

        Required("text", input.Text, TextMaxLength);
        if (errors.Count > 0)
        {
            return false;
        }

        template = kind == TemplateKind.Email
            ? new ValidTemplate(input.Subject, input.Html, input.Text!)
            : new ValidTemplate(null, null, input.Text!);
        return true;
    }
}
