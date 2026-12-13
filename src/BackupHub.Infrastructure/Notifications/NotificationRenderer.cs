using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using BackupHub.Application.Alerts;
using BackupHub.Application.Branding;
using BackupHub.Domain.Notifications;
using BackupHub.Infrastructure.Alerts;
using Fluid;
using Microsoft.Extensions.Options;

namespace BackupHub.Infrastructure.Notifications;

/// <summary>
/// Writes the notifications with Fluid (Liquid, no code execution): the wording of each event in the instance's language
/// (<c>messages.fr.json</c>, <c>messages.en.json</c>), then a layout in HTML and one in plain text for an e-mail, or a
/// short text for a chat channel. The templates see only <see cref="MailView"/> and <see cref="MailRow"/>. The product
/// name, accent colour, footer and support address come from the brand; nothing about the brand is written in a template.
/// </summary>
internal sealed class NotificationRenderer(IBrandProvider brand, IOptions<AlertsOptions> options) : IMailRenderer
{
    private static readonly FluidParser Parser = new();

    private static readonly TemplateOptions TemplateOptions = CreateTemplateOptions();

    private static readonly Lazy<Layouts> LayoutCache = new(LoadLayouts);

    private static readonly Dictionary<string, Messages> MessageCache = new(StringComparer.Ordinal);

    // Status colours of the design system (danger, success, warning, accent-neutral), repeated here since an e-mail has no CSS variables.
    private const string Danger = "#EF4444";
    private const string Success = "#22C55E";
    private const string Warning = "#F59E0B";
    private const string Neutral = "#7B7F87";

    public async Task<OutgoingMail> RenderAsync(NotificationEvent notificationEvent, IReadOnlyList<NotificationModel> items, IReadOnlyList<string> recipients, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(recipients);
        var view = await BuildAsync(notificationEvent, items, null, cancellationToken);
        var layouts = LayoutCache.Value;
        var html = await RenderLayoutAsync(layouts.Html, view, HtmlEncoder.Default);
        var plain = await RenderLayoutAsync(layouts.Text, view, NullEncoder.Default);
        return new OutgoingMail(recipients, view.Subject, html, plain);
    }

    /// <summary>The content of a notification, for a chat channel or the webhook. <paramref name="channelName"/>: set for a test.</summary>
    public Task<MailView> BuildAsync(NotificationEvent notificationEvent, IReadOnlyList<NotificationModel> items, string? channelName, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(items);
        return items.Count == 0 ? throw new ArgumentException("A notification has at least one item.", nameof(items)) : BuildCoreAsync(notificationEvent, items, channelName, cancellationToken);
    }

    /// <summary>The plain text of a chat message: title, introduction, rows, link. Bounded to <paramref name="maxLength"/>.</summary>
    public static string PlainText(MailView view, int maxLength)
    {
        ArgumentNullException.ThrowIfNull(view);
        var text = new StringBuilder();
        text.Append(view.Title).Append('\n').Append(view.Intro);
        if (view.Rows.Count > 0)
        {
            text.Append('\n');
            foreach (var row in view.Rows)
            {
                text.Append('\n').Append(row.Label).Append(": ").Append(row.Value);
            }
        }

        if (view.Link.Length > 0)
        {
            text.Append("\n\n").Append(view.Link);
        }

        var value = text.ToString();
        return value.Length <= maxLength ? value : value[..(maxLength - 3)] + "...";
    }

    private async Task<MailView> BuildCoreAsync(NotificationEvent notificationEvent, IReadOnlyList<NotificationModel> items, string? channelName, CancellationToken cancellationToken)
    {
        var document = (await brand.GetAsync(cancellationToken)).Brand;
        var locale = document.DefaultLocale.StartsWith("en", StringComparison.OrdinalIgnoreCase) ? "en" : "fr";
        // The server may run with invariant globalization (no culture data): numbers and dates are written by hand.
        var comma = locale == "fr";
        var messages = LoadMessages(locale);
        var key = KindKey(notificationEvent, channelName);
        var text = messages.Kinds[key];
        var labels = messages.Labels;
        var units = messages.Units;

        var first = items[0];
        var scope = Scope(first, document.ProductName, channelName, messages, comma);
        var title = await RenderTextAsync(text.Title, scope);
        string subject;
        string intro;
        var rows = new List<MailRow>();
        if (items.Count == 1)
        {
            subject = await RenderTextAsync(text.Subject, scope);
            intro = await RenderTextAsync(text.Intro, scope);
            AddRows(rows, notificationEvent, first, labels, units, comma);
        }
        else
        {
            var grouped = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["productName"] = document.ProductName,
                ["count"] = items.Count.ToString(CultureInfo.InvariantCulture),
                ["title"] = title,
            };
            subject = await RenderTextAsync(messages.Grouped.Subject, grouped);
            intro = await RenderTextAsync(messages.Grouped.Intro, grouped);
            foreach (var item in items)
            {
                rows.Add(new MailRow
                {
                    Label = item.JobName ?? item.AgentName ?? item.DestinationName ?? "-",
                    Value = await RenderTextAsync(text.Intro, Scope(item, document.ProductName, channelName, messages, comma)),
                });
            }
        }

        return new MailView
        {
            Lang = locale,
            Subject = subject.ReplaceLineEndings(" "),
            ProductName = document.ProductName,
            Accent = Safe(document.Theme.Accent, "#F26A2E"),
            AccentForeground = Safe(document.Theme.AccentForeground, "#FFFFFF"),
            StatusLabel = text.Status,
            StatusColor = notificationEvent switch
            {
                NotificationEvent.RunFailed or NotificationEvent.IntegrityFailed or NotificationEvent.RestoreTestFailed or NotificationEvent.AgentOffline => Danger,
                NotificationEvent.RunSucceeded or NotificationEvent.Recovered or NotificationEvent.AgentOnline => Success,
                NotificationEvent.JobLate or NotificationEvent.CertificateExpiring or NotificationEvent.QuotaNearlyFull or NotificationEvent.DeletionRequested => Warning,
                _ => Neutral,
            },
            Severity = notificationEvent switch
            {
                NotificationEvent.RunFailed or NotificationEvent.IntegrityFailed or NotificationEvent.RestoreTestFailed or NotificationEvent.AgentOffline => "danger",
                NotificationEvent.RunSucceeded or NotificationEvent.Recovered or NotificationEvent.AgentOnline => "success",
                NotificationEvent.JobLate or NotificationEvent.CertificateExpiring or NotificationEvent.QuotaNearlyFull or NotificationEvent.DeletionRequested => "warning",
                _ => "info",
            },
            Title = title,
            Intro = intro,
            Rows = rows,
            Link = LinkFor(notificationEvent, items),
            LinkLabel = await RenderTextAsync(labels["open"], scope),
            Footer = document.Footer,
            SupportEmail = document.SupportEmail,
        };
    }

    private static Dictionary<string, string> Scope(NotificationModel model, string productName, string? channelName, Messages messages, bool comma)
    {
        var units = messages.Units;
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["productName"] = productName,
            ["channel"] = channelName ?? string.Empty,
            ["job"] = model.JobName ?? string.Empty,
            ["agent"] = model.AgentName ?? string.Empty,
            ["destination"] = model.DestinationName ?? string.Empty,
            ["delay"] = model.LateAfterMinutes is { } minutes ? FormatSpan(TimeSpan.FromMinutes(minutes), units) : string.Empty,
            ["percent"] = model.UsedPercent?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            ["threshold"] = model.ThresholdPercent?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            ["expires"] = model.ExpiresAt is { } expires ? FormatTime(expires) : string.Empty,
            ["effectiveAt"] = model.EffectiveAt is { } effective ? FormatTime(effective) : string.Empty,
            ["snapshots"] = model.SnapshotCount?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            ["after"] = messages.RecoveredFrom[model.RecoveredFrom == NotificationEvent.JobLate ? "late" : "failure"],
        };
    }

    private static void AddRows(List<MailRow> rows, NotificationEvent notificationEvent, NotificationModel model, Dictionary<string, string> labels, Dictionary<string, string> units, bool comma)
    {
        void Add(string labelKey, string? value)
        {
            if (!string.IsNullOrEmpty(value))
            {
                rows.Add(new MailRow { Label = labels[labelKey], Value = value });
            }
        }

        switch (notificationEvent)
        {
            case NotificationEvent.AgentOffline or NotificationEvent.AgentOnline:
                Add("agent", model.AgentName);
                Add("lastSeen", model.LastSeenAt is { } seen ? FormatTime(seen) : units["never"]);
                return;
            case NotificationEvent.CertificateExpiring:
                Add("agent", model.AgentName);
                Add("expires", model.ExpiresAt is { } expires ? FormatTime(expires) : null);
                return;
            case NotificationEvent.QuotaNearlyFull:
                Add("destination", model.DestinationName);
                Add("used", model.UsedPercent is { } used ? $"{used} %" : null);
                Add("threshold", model.ThresholdPercent is { } threshold ? $"{threshold} %" : null);
                return;
            case NotificationEvent.DeletionRequested:
                Add("job", model.JobName);
                Add("agent", model.AgentName);
                Add("snapshots", model.SnapshotCount?.ToString(CultureInfo.InvariantCulture));
                Add("effectiveAt", model.EffectiveAt is { } effective ? FormatTime(effective) : null);
                return;
            case NotificationEvent.IntegrityFailed or NotificationEvent.RestoreTestFailed:
                Add("job", model.JobName);
                Add("agent", model.AgentName);
                Add("finished", model.FinishedAt is { } done ? FormatTime(done) : null);
                Add("message", NotificationText.Clean(model.Error));
                return;
            default:
                break;
        }

        Add("job", model.JobName);
        Add("agent", model.AgentName);
        Add("started", model.StartedAt is { } started ? FormatTime(started) : null);
        Add("finished", model.FinishedAt is { } finished ? FormatTime(finished) : null);
        Add("duration", model.DurationMs is { } ms ? FormatSpan(TimeSpan.FromMilliseconds(ms), units) : null);
        Add("added", model.DataAddedBytes is { } added ? FormatBytes(added, comma) : null);
        Add("processed", model.TotalBytesProcessed is { } processed ? FormatBytes(processed, comma) : null);
        if (notificationEvent == NotificationEvent.JobLate)
        {
            Add("lastSuccess", model.LastSuccessAt is { } last ? FormatTime(last) : units["never"]);
            Add("lateAfter", model.LateAfterMinutes is { } minutes ? FormatSpan(TimeSpan.FromMinutes(minutes), units) : null);
        }

        // Cleaned when queued; cleaned again for the messages queued before phase 08.
        Add("error", NotificationText.Clean(model.Error));
    }

    private string LinkFor(NotificationEvent notificationEvent, IReadOnlyList<NotificationModel> items)
    {
        if (options.Value.PublicUrl is not { } baseUrl)
        {
            return string.Empty;
        }

        var model = items[0];
        var single = items.Count == 1;
        string? path = notificationEvent switch
        {
            NotificationEvent.AgentOffline or NotificationEvent.AgentOnline or NotificationEvent.CertificateExpiring =>
                single && model.AgentId is { } agentId ? $"agents/{agentId:D}" : "agents",
            NotificationEvent.QuotaNearlyFull => "destinations",
            NotificationEvent.IntegrityFailed => "integrity",
            NotificationEvent.RestoreTestFailed when single && model.JobId is { } jobId => $"jobs/{jobId:D}?tab=tests",
            NotificationEvent.DeletionRequested when single && model.JobId is { } jobId => $"jobs/{jobId:D}?tab=deletions",
            NotificationEvent.RestoreTestFailed or NotificationEvent.DeletionRequested => "jobs",
            NotificationEvent.Test => null,
            _ when single && model.JobId is { } jobId => $"runs?job={jobId:D}" + (model.RunId is { } runId ? $"&run={runId:D}" : string.Empty),
            _ => "runs",
        };
        return path is null ? string.Empty : new Uri(new Uri(baseUrl.AbsoluteUri.TrimEnd('/') + "/"), path).AbsoluteUri;
    }

    private static string KindKey(NotificationEvent notificationEvent, string? channelName) => notificationEvent switch
    {
        NotificationEvent.RunFailed => "failed",
        NotificationEvent.RunSucceeded => "succeeded",
        NotificationEvent.JobLate => "late",
        NotificationEvent.Recovered => "recovered",
        NotificationEvent.Test => channelName is null ? "test" : "channelTest",
        _ => NotificationEvents.Name(notificationEvent),
    };

    /// <summary>A colour from the brand goes into an attribute: only a plain hexadecimal colour is let through.</summary>
    private static string Safe(string color, string fallback) =>
        color.Length is 4 or 7 && color[0] == '#' && color.Skip(1).All(char.IsAsciiHexDigit) ? color : fallback;

    private static async Task<string> RenderTextAsync(string source, Dictionary<string, string> scope)
    {
        if (!Parser.TryParse(source, out var template, out var error))
        {
            throw new InvalidOperationException("A notification text is not valid Liquid: " + error);
        }

        var context = new TemplateContext(TemplateOptions);
        foreach (var (name, value) in scope)
        {
            context.SetValue(name, value);
        }

        return await template.RenderAsync(context, NullEncoder.Default);
    }

    private static async Task<string> RenderLayoutAsync(IFluidTemplate template, MailView view, TextEncoder encoder)
    {
        var context = new TemplateContext(view, TemplateOptions);
        return (await template.RenderAsync(context, encoder)).Trim();
    }

    private static TemplateOptions CreateTemplateOptions()
    {
        var options = new TemplateOptions();
        options.MemberAccessStrategy.MemberNameStrategy = MemberNameStrategies.CamelCase;
        options.MemberAccessStrategy.Register<MailView>();
        options.MemberAccessStrategy.Register<MailRow>();
        return options;
    }

    private static Layouts LoadLayouts() => new(ParseResource("layout.html.liquid"), ParseResource("layout.txt.liquid"));

    private static IFluidTemplate ParseResource(string name) =>
        Parser.TryParse(ReadResource(name), out var template, out var error)
            ? template
            : throw new InvalidOperationException($"The mail layout {name} is not valid: {error}");

    private static string ReadResource(string name)
    {
        using var stream = typeof(NotificationRenderer).Assembly.GetManifestResourceStream("alerts/templates/" + name)
            ?? throw new InvalidOperationException($"The mail resource {name} is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static Messages LoadMessages(string locale)
    {
        lock (MessageCache)
        {
            if (!MessageCache.TryGetValue(locale, out var messages))
            {
                messages = JsonSerializer.Deserialize<Messages>(ReadResource($"messages.{locale}.json"), JsonSerializerOptions.Web)
                    ?? throw new InvalidOperationException("The notification wording is empty.");
                MessageCache[locale] = messages;
            }

            return messages;
        }
    }

    private static string FormatTime(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC";

    private static string FormatSpan(TimeSpan span, Dictionary<string, string> units)
    {
        if (span.TotalDays >= 2)
        {
            return $"{(int)span.TotalDays} {units["day"]}";
        }

        if (span.TotalHours >= 1)
        {
            return $"{(int)span.TotalHours} {units["hour"]}" + (span.Minutes > 0 ? $" {span.Minutes} {units["minute"]}" : string.Empty);
        }

        return span.TotalMinutes >= 1
            ? $"{(int)span.TotalMinutes} {units["minute"]} {span.Seconds} {units["second"]}"
            : $"{Math.Max(0, (int)span.TotalSeconds)} {units["second"]}";
    }

    private static string FormatBytes(long bytes, bool comma)
    {
        string[] suffixes = ["B", "KiB", "MiB", "GiB", "TiB"];
        var value = (double)bytes;
        var index = 0;
        while (value >= 1024 && index < suffixes.Length - 1)
        {
            value /= 1024;
            index++;
        }

        var number = index == 0
            ? bytes.ToString(CultureInfo.InvariantCulture)
            : value.ToString("0.#", CultureInfo.InvariantCulture);
        return $"{(comma ? number.Replace('.', ',') : number)} {suffixes[index]}";
    }

    private sealed record Layouts(IFluidTemplate Html, IFluidTemplate Text);

    private sealed record Messages(
        Dictionary<string, KindText> Kinds,
        GroupedText Grouped,
        Dictionary<string, string> Labels,
        Dictionary<string, string> Units,
        Dictionary<string, string> RecoveredFrom);

    private sealed record KindText(string Status, string Subject, string Title, string Intro);

    private sealed record GroupedText(string Subject, string Intro);
}

/// <summary>What the layouts can read; nothing else is reachable from a template.</summary>
internal sealed class MailView
{
    public string Lang { get; init; } = "fr";

    public string Subject { get; init; } = string.Empty;

    public string ProductName { get; init; } = string.Empty;

    public string Accent { get; init; } = string.Empty;

    public string AccentForeground { get; init; } = string.Empty;

    public string StatusLabel { get; init; } = string.Empty;

    public string StatusColor { get; init; } = string.Empty;

    /// <summary><c>danger</c>, <c>success</c>, <c>warning</c> or <c>info</c>.</summary>
    public string Severity { get; init; } = "info";

    public string Title { get; init; } = string.Empty;

    public string Intro { get; init; } = string.Empty;

    public IReadOnlyList<MailRow> Rows { get; init; } = [];

    public string Link { get; init; } = string.Empty;

    public string LinkLabel { get; init; } = string.Empty;

    public string Footer { get; init; } = string.Empty;

    public string SupportEmail { get; init; } = string.Empty;
}

internal sealed class MailRow
{
    public string Label { get; init; } = string.Empty;

    public string Value { get; init; } = string.Empty;
}
