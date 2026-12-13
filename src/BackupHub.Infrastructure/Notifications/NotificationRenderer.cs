using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using BackupHub.Application.Alerts;
using BackupHub.Application.Branding;
using BackupHub.Domain.Notifications;
using BackupHub.Infrastructure.Alerts;
using BackupHub.Infrastructure.Persistence;
using Fluid;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BackupHub.Infrastructure.Notifications;

/// <summary>
/// Writes the notifications with Fluid (Liquid, no code execution): the wording of each event in the instance's language
/// (<c>messages.fr.json</c>, <c>messages.en.json</c>), then a template per event, language and kind of channel (W03): the
/// administrator's when there is one, the default one otherwise (HTML and plain-text layouts for an e-mail, a short text
/// for a chat channel). Every template runs in <see cref="TemplateSandbox"/> and sees only <see cref="MailView"/>. The
/// product name, accent colour, footer and support address come from the brand; nothing about the brand is written in a
/// template. A custom template that fails when sending gives way to the default one: a notification is never lost to it.
/// </summary>
internal sealed partial class NotificationRenderer(
    IBrandProvider brand,
    IOptions<AlertsOptions> options,
    BackupHubDbContext db,
    ILogger<NotificationRenderer> logger) : IMailRenderer
{
    private static readonly FluidParser Parser = new();

    private static readonly TemplateOptions TemplateOptions = CreateTemplateOptions();

    private static readonly Lazy<DefaultTemplates> Defaults = new(LoadDefaults);

    private static readonly Dictionary<string, Messages> MessageCache = new(StringComparer.Ordinal);

    // Status colours of the design system (danger, success, warning, accent-neutral), repeated here since an e-mail has no CSS variables.
    private const string Danger = "#EF4444";
    private const string Success = "#22C55E";
    private const string Warning = "#F59E0B";
    private const string Neutral = "#7B7F87";

    /// <summary>The name of the channel in the sample of a test message (preview of the chat template).</summary>
    private const string SampleChannel = "Ops";

    public async Task<OutgoingMail> RenderAsync(NotificationEvent notificationEvent, IReadOnlyList<NotificationModel> items, IReadOnlyList<string> recipients, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(recipients);
        var view = await BuildAsync(notificationEvent, items, null, cancellationToken);
        var mail = await RenderInForceAsync(view, notificationEvent, TemplateKind.Email, cancellationToken);
        return new OutgoingMail(recipients, mail.Subject!, mail.Html!, mail.Text);
    }

    /// <summary>The content of a notification, for a chat channel or the webhook. <paramref name="channelName"/>: set for a test.</summary>
    public Task<MailView> BuildAsync(NotificationEvent notificationEvent, IReadOnlyList<NotificationModel> items, string? channelName, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(items);
        return items.Count == 0 ? throw new ArgumentException("A notification has at least one item.", nameof(items)) : BuildCoreAsync(notificationEvent, items, channelName, null, cancellationToken);
    }

    /// <summary>The text of a chat message (Discord, Slack, Telegram, ntfy), bounded to <paramref name="maxLength"/>.</summary>
    public async Task<string> RenderChatAsync(MailView view, NotificationEvent notificationEvent, int maxLength, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(view);
        var rendered = await RenderInForceAsync(view, notificationEvent, TemplateKind.Text, cancellationToken);
        return Bound(rendered.Text, maxLength);
    }

    /// <summary>The source of the default template of a kind (the same for every event and language: the wording comes from the variables).</summary>
    public static ValidTemplate DefaultSource(TemplateKind kind)
    {
        var defaults = Defaults.Value;
        return kind == TemplateKind.Email
            ? new ValidTemplate(defaults.Subject.Source, defaults.Html.Source, defaults.Text.Source)
            : new ValidTemplate(null, null, defaults.Chat.Source);
    }

    /// <summary>
    /// Renders <paramref name="source"/> on sample data of the event, in <paramref name="locale"/>, with the brand in force:
    /// the preview of the editor, and the check before a template is saved.
    /// </summary>
    /// <returns>The message, or the errors by field (<c>subject</c>, <c>html</c>, <c>text</c>).</returns>
    public async Task<(RenderedTemplate? Rendered, Dictionary<string, string[]>? Errors)> PreviewAsync(
        NotificationEvent notificationEvent,
        string locale,
        TemplateKind kind,
        ValidTemplate source,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        var channelName = notificationEvent == NotificationEvent.Test && kind == TemplateKind.Text ? SampleChannel : null;
        var view = await BuildCoreAsync(notificationEvent, [Sample(notificationEvent)], channelName, locale, cancellationToken);
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);

        async Task<string?> FieldAsync(string field, string? text, TextEncoder encoder)
        {
            if (text is null)
            {
                return null;
            }

            if (TemplateSandbox.TryParse(text, out var template) is { } error)
            {
                errors[field] = [error];
                return null;
            }

            try
            {
                return await TemplateSandbox.RenderAsync(template!, view, encoder, cancellationToken);
            }
            catch (TemplateRenderException exception)
            {
                errors[field] = [exception.Message];
                return null;
            }
        }

        var subject = await FieldAsync("subject", source.Subject, NullEncoder.Default);
        var html = await FieldAsync("html", source.Html, HtmlEncoder.Default);
        var text = await FieldAsync("text", source.Text, NullEncoder.Default);
        if (errors.Count > 0)
        {
            return (null, errors);
        }

        return (kind == TemplateKind.Email ? new RenderedTemplate(Subject(subject!), html!.Trim(), text!.Trim()) : new RenderedTemplate(null, null, text!.Trim()), null);
    }

    /// <summary>A text cut to <paramref name="maxLength"/> characters, an ellipsis showing the cut.</summary>
    public static string Bound(string value, int maxLength)
    {
        ArgumentNullException.ThrowIfNull(value);
        return value.Length <= maxLength ? value : value[..(maxLength - 3)] + "...";
    }

    private async Task<RenderedTemplate> RenderInForceAsync(MailView view, NotificationEvent notificationEvent, TemplateKind kind, CancellationToken cancellationToken)
    {
        var custom = await db.MessageTemplates.AsNoTracking()
            .SingleOrDefaultAsync(t => t.Event == notificationEvent && t.Locale == view.Lang && t.Kind == kind, cancellationToken);
        if (custom is not null)
        {
            try
            {
                return await RenderSourceAsync(view, kind, new ValidTemplate(custom.Subject, custom.Html, custom.Text), cancellationToken);
            }
            catch (TemplateRenderException exception)
            {
                // The reason only: never the source nor the values.
                LogCustomTemplateFailed(logger, NotificationEvents.Name(notificationEvent), view.Lang, MessageTemplate.KindName(kind), exception.Message);
            }
        }

        var defaults = Defaults.Value;
        return kind == TemplateKind.Email
            ? new RenderedTemplate(
                Subject(await TemplateSandbox.RenderAsync(defaults.Subject.Template, view, NullEncoder.Default, cancellationToken)),
                (await TemplateSandbox.RenderAsync(defaults.Html.Template, view, HtmlEncoder.Default, cancellationToken)).Trim(),
                (await TemplateSandbox.RenderAsync(defaults.Text.Template, view, NullEncoder.Default, cancellationToken)).Trim())
            : new RenderedTemplate(null, null, (await TemplateSandbox.RenderAsync(defaults.Chat.Template, view, NullEncoder.Default, cancellationToken)).Trim());
    }

    /// <exception cref="TemplateRenderException">A field is not valid, or failed.</exception>
    private static async Task<RenderedTemplate> RenderSourceAsync(MailView view, TemplateKind kind, ValidTemplate source, CancellationToken cancellationToken)
    {
        async Task<string> FieldAsync(string text, TextEncoder encoder) =>
            TemplateSandbox.TryParse(text, out var template) is { } error
                ? throw new TemplateRenderException("The template is not valid: " + error)
                : await TemplateSandbox.RenderAsync(template!, view, encoder, cancellationToken);

        var text = (await FieldAsync(source.Text, NullEncoder.Default)).Trim();
        if (kind == TemplateKind.Text)
        {
            return new RenderedTemplate(null, null, text);
        }

        var subject = Subject(await FieldAsync(source.Subject ?? string.Empty, NullEncoder.Default));
        var html = (await FieldAsync(source.Html ?? string.Empty, HtmlEncoder.Default)).Trim();
        return new RenderedTemplate(subject, html, text);
    }

    /// <summary>A subject is one line: a line break written by a template cannot add a header.</summary>
    private static string Subject(string value) => Bound(value.ReplaceLineEndings(" ").Trim(), MessageTemplate.SubjectMaxLength);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The custom notification template {Event}/{Locale}/{Kind} failed ({Reason}); the default template is used.")]
    private static partial void LogCustomTemplateFailed(ILogger logger, string @event, string locale, string kind, string reason);

    private async Task<MailView> BuildCoreAsync(NotificationEvent notificationEvent, IReadOnlyList<NotificationModel> items, string? channelName, string? forcedLocale, CancellationToken cancellationToken)
    {
        var document = (await brand.GetAsync(cancellationToken)).Brand;
        var locale = forcedLocale ?? (document.DefaultLocale.StartsWith("en", StringComparison.OrdinalIgnoreCase) ? "en" : "fr");
        // The server may run with invariant globalization (no culture data): numbers and dates are written by hand.
        var comma = locale == "fr";
        var messages = LoadMessages(locale);
        var key = KindKey(notificationEvent, channelName);
        var text = messages.Kinds[key];
        var labels = messages.Labels;
        var units = messages.Units;

        var first = items[0];
        var scope = await ScopeAsync(first, document.ProductName, channelName, messages, comma);
        var title = await RenderTextAsync(text.Title, scope);
        string subject;
        string intro;
        var rows = new List<MailRow>();
        if (items.Count == 1)
        {
            subject = await RenderTextAsync(text.Subject, scope);
            intro = await RenderTextAsync(text.Intro, scope);
            AddRows(rows, notificationEvent, first, labels, units, comma);
            if (notificationEvent == NotificationEvent.WeeklyReport && first.Report is { } report)
            {
                await AddReportRowsAsync(rows, report, messages, comma);
            }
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
                    Value = await RenderTextAsync(text.Intro, await ScopeAsync(item, document.ProductName, channelName, messages, comma)),
                });
            }
        }

        return new MailView
        {
            Lang = locale,
            Event = NotificationEvents.Name(notificationEvent),
            Count = items.Count,
            Channel = channelName ?? string.Empty,
            Items = [.. items.Select(item => Item(item, messages, comma))],
            Subject = subject.ReplaceLineEndings(" "),
            ProductName = document.ProductName,
            Accent = Safe(document.Theme.Accent, "#F26A2E"),
            AccentForeground = Safe(document.Theme.AccentForeground, "#FFFFFF"),
            StatusLabel = text.Status,
            StatusColor = notificationEvent switch
            {
                NotificationEvent.RunFailed or NotificationEvent.IntegrityFailed or NotificationEvent.RestoreTestFailed or NotificationEvent.AgentOffline => Danger,
                NotificationEvent.RunSucceeded or NotificationEvent.Recovered or NotificationEvent.AgentOnline => Success,
                NotificationEvent.JobLate or NotificationEvent.CertificateExpiring or NotificationEvent.QuotaNearlyFull or NotificationEvent.DeletionRequested or NotificationEvent.Anomaly => Warning,
                _ => Neutral,
            },
            Severity = notificationEvent switch
            {
                NotificationEvent.RunFailed or NotificationEvent.IntegrityFailed or NotificationEvent.RestoreTestFailed or NotificationEvent.AgentOffline => "danger",
                NotificationEvent.RunSucceeded or NotificationEvent.Recovered or NotificationEvent.AgentOnline => "success",
                NotificationEvent.JobLate or NotificationEvent.CertificateExpiring or NotificationEvent.QuotaNearlyFull or NotificationEvent.DeletionRequested or NotificationEvent.Anomaly => "warning",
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

    /// <summary>The raw data of an occurrence, written as text, for the custom templates. The error is always cleaned (S12).</summary>
    private static TemplateItem Item(NotificationModel model, Messages messages, bool comma)
    {
        var units = messages.Units;
        static string Time(DateTimeOffset? value) => value is { } time ? FormatTime(time) : string.Empty;
        static string Number(long? value) => value?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        return new TemplateItem
        {
            Job = model.JobName ?? string.Empty,
            Agent = model.AgentName ?? string.Empty,
            Destination = model.DestinationName ?? string.Empty,
            Started = Time(model.StartedAt),
            Finished = Time(model.FinishedAt),
            Duration = model.DurationMs is { } ms ? FormatSpan(TimeSpan.FromMilliseconds(ms), units) : string.Empty,
            Added = model.DataAddedBytes is { } added ? FormatBytes(added, comma) : string.Empty,
            Processed = model.TotalBytesProcessed is { } processed ? FormatBytes(processed, comma) : string.Empty,
            Error = NotificationText.Clean(model.Error) ?? string.Empty,
            LastSuccess = Time(model.LastSuccessAt),
            LateAfter = model.LateAfterMinutes is { } minutes ? FormatSpan(TimeSpan.FromMinutes(minutes), units) : string.Empty,
            LastSeen = Time(model.LastSeenAt),
            Expires = Time(model.ExpiresAt),
            UsedPercent = Number(model.UsedPercent),
            ThresholdPercent = Number(model.ThresholdPercent),
            Snapshots = Number(model.SnapshotCount),
            EffectiveAt = Time(model.EffectiveAt),
            RecoveredFrom = model.RecoveredFrom is null ? string.Empty : messages.RecoveredFrom[model.RecoveredFrom == NotificationEvent.JobLate ? "late" : "failure"],
            Metric = model.AnomalyMetric switch
            {
                AnomalyMetric.DataAdded => "dataAdded",
                AnomalyMetric.Duration => "duration",
                _ => string.Empty,
            },
            Value = model.AnomalyMetric is { } metric ? FormatMetric(metric, model.AnomalyValue ?? 0, units, comma) : string.Empty,
            Usual = model.AnomalyMetric is { } usualMetric ? FormatMetric(usualMetric, model.AnomalyUsual ?? 0, units, comma) : string.Empty,
            Ratio = model.AnomalyRatio is { } ratio ? FormatNumber(ratio, comma) : string.Empty,
        };
    }

    /// <summary>The occurrence shown by the preview: every field set, the event deciding which ones show.</summary>
    private static NotificationModel Sample(NotificationEvent notificationEvent)
    {
        var finished = new DateTimeOffset(2026, 1, 15, 2, 4, 12, TimeSpan.Zero);
        var failed = notificationEvent is NotificationEvent.RunFailed or NotificationEvent.IntegrityFailed or NotificationEvent.RestoreTestFailed;
        return new NotificationModel
        {
            JobName = "Documents",
            AgentName = "vps-01",
            JobId = new Guid("0194a1c2-0000-7000-8000-000000000001"),
            RunId = new Guid("0194a1c2-0000-7000-8000-000000000002"),
            AgentId = new Guid("0194a1c2-0000-7000-8000-000000000003"),
            StartedAt = finished.AddSeconds(-252),
            FinishedAt = finished,
            DurationMs = 252_000,
            DataAddedBytes = 150L * 1024 * 1024,
            TotalBytesProcessed = 12L * 1024 * 1024 * 1024,
            Error = failed ? "Fatal: unable to open the repository: connection refused" : null,
            LastSuccessAt = finished.AddDays(-2),
            LateAfterMinutes = 26 * 60,
            LastSeenAt = finished.AddMinutes(-20),
            ExpiresAt = finished.AddDays(9),
            DestinationId = new Guid("0194a1c2-0000-7000-8000-000000000004"),
            DestinationName = "Google Drive",
            UsedPercent = 91,
            ThresholdPercent = 85,
            OperationId = new Guid("0194a1c2-0000-7000-8000-000000000005"),
            SnapshotCount = 3,
            EffectiveAt = finished.AddHours(24),
            RecoveredFrom = notificationEvent == NotificationEvent.Recovered ? NotificationEvent.RunFailed : null,
            AnomalyMetric = notificationEvent == NotificationEvent.Anomaly ? Domain.Notifications.AnomalyMetric.DataAdded : null,
            AnomalyValue = notificationEvent == NotificationEvent.Anomaly ? 1400L * 1024 * 1024 : null,
            AnomalyUsual = notificationEvent == NotificationEvent.Anomaly ? 100L * 1024 * 1024 : null,
            AnomalyRatio = notificationEvent == NotificationEvent.Anomaly ? 14 : null,
            Report = notificationEvent == NotificationEvent.WeeklyReport ? SampleReport(finished) : null,
        };
    }

    private static WeeklyReport SampleReport(DateTimeOffset end)
    {
        var agentId = new Guid("0194a1c2-0000-7000-8000-000000000003");
        var jobId = new Guid("0194a1c2-0000-7000-8000-000000000001");
        return new WeeklyReport(
            end.AddDays(-7),
            end,
            new ReportTotals(2, 3, 19, 2, 2100L * 1024 * 1024, 1),
            [new ReportAgent(agentId, "vps-01", true, end, 2, 14, 0), new ReportAgent(Guid.Empty, "nas", false, end.AddDays(-2), 1, 5, 2)],
            [
                new ReportJob(jobId, "Documents", "vps-01", true, 7, 0, 1600L * 1024 * 1024, end.AddHours(-6), false),
                new ReportJob(Guid.Empty, "Mails", "vps-01", true, 7, 0, 300L * 1024 * 1024, end.AddHours(-2), false),
                new ReportJob(Guid.Empty, "Photos", "nas", true, 5, 2, 200L * 1024 * 1024, end.AddDays(-2), true),
            ],
            [new ReportDestination(new Guid("0194a1c2-0000-7000-8000-000000000004"), "Google Drive", 48L * 1024 * 1024 * 1024, 91)],
            [new ReportAnomaly(jobId, "Documents", Domain.Notifications.AnomalyMetric.DataAdded, 1400L * 1024 * 1024, 100L * 1024 * 1024, 14, end.AddDays(-3))],
            [
                new ReportAction(ReportActionKind.AgentOffline, "nas"),
                new ReportAction(ReportActionKind.JobLate, "Photos"),
                new ReportAction(ReportActionKind.QuotaNearlyFull, "Google Drive"),
                new ReportAction(ReportActionKind.CheckAnomaly, "Documents"),
            ]);
    }

    private static async Task<Dictionary<string, string>> ScopeAsync(NotificationModel model, string productName, string? channelName, Messages messages, bool comma)
    {
        var units = messages.Units;
        var scope = new Dictionary<string, string>(StringComparer.Ordinal)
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
        if (model.AnomalyMetric is { } metric)
        {
            scope["detail"] = await AnomalyDetailAsync(metric, model.AnomalyValue ?? 0, model.AnomalyUsual ?? 0, model.AnomalyRatio, messages, comma);
        }

        if (model.Report is { } report)
        {
            scope["start"] = FormatTime(report.PeriodStart);
            scope["end"] = FormatTime(report.PeriodEnd);
            scope["succeeded"] = report.Totals.RunsSucceeded.ToString(CultureInfo.InvariantCulture);
            scope["failed"] = report.Totals.RunsFailed.ToString(CultureInfo.InvariantCulture);
            scope["added"] = FormatBytes(report.Totals.DataAddedBytes, comma);
            scope["anomalies"] = report.Totals.Anomalies.ToString(CultureInfo.InvariantCulture);
        }

        return scope;
    }

    /// <summary>« volume added 15 times the usual (1.5 GiB for about 100 MiB), check... » (F35).</summary>
    private static Task<string> AnomalyDetailAsync(AnomalyMetric metric, long value, long usual, double? ratio, Messages messages, bool comma)
    {
        var key = metric == AnomalyMetric.Duration ? "duration" : ratio is null ? "dataAddedFromZero" : "dataAdded";
        return RenderTextAsync(messages.Anomaly[key], new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["ratio"] = ratio is { } times ? FormatNumber(times, comma) : string.Empty,
            ["value"] = FormatMetric(metric, value, messages.Units, comma),
            ["usual"] = FormatMetric(metric, usual, messages.Units, comma),
        });
    }

    private static string FormatMetric(AnomalyMetric metric, long value, Dictionary<string, string> units, bool comma) =>
        metric == AnomalyMetric.Duration ? FormatSpan(TimeSpan.FromMilliseconds(value), units) : FormatBytes(value, comma);

    private static string FormatNumber(double value, bool comma)
    {
        var text = value.ToString("0.#", CultureInfo.InvariantCulture);
        return comma ? text.Replace('.', ',') : text;
    }

    /// <summary>The weekly report as rows (F33): totals, agents, jobs, destinations, anomalies, then the actions.</summary>
    private static async Task AddReportRowsAsync(List<MailRow> rows, WeeklyReport report, Messages messages, bool comma)
    {
        var labels = messages.Labels;
        var text = messages.Report;
        var units = messages.Units;
        rows.Add(new MailRow { Label = labels["period"], Value = $"{FormatTime(report.PeriodStart)} - {FormatTime(report.PeriodEnd)}" });
        rows.Add(new MailRow { Label = labels["succeededCount"], Value = report.Totals.RunsSucceeded.ToString(CultureInfo.InvariantCulture) });
        rows.Add(new MailRow { Label = labels["failedCount"], Value = report.Totals.RunsFailed.ToString(CultureInfo.InvariantCulture) });
        rows.Add(new MailRow { Label = labels["addedTotal"], Value = FormatBytes(report.Totals.DataAddedBytes, comma) });
        rows.Add(new MailRow { Label = labels["anomalyCount"], Value = report.Totals.Anomalies.ToString(CultureInfo.InvariantCulture) });
        foreach (var agent in report.Agents)
        {
            rows.Add(new MailRow
            {
                Label = await RenderTextAsync(text.AgentLabel, new() { ["name"] = agent.Name }),
                Value = await RenderTextAsync(agent.Online ? text.AgentOnline : text.AgentOffline, new()
                {
                    ["seen"] = agent.LastSeenAt is { } seen ? FormatTime(seen) : units["never"],
                    ["jobs"] = agent.Jobs.ToString(CultureInfo.InvariantCulture),
                    ["succeeded"] = agent.RunsSucceeded.ToString(CultureInfo.InvariantCulture),
                    ["failed"] = agent.RunsFailed.ToString(CultureInfo.InvariantCulture),
                }),
            });
        }

        foreach (var job in report.Jobs)
        {
            var state = !job.Enabled ? text.Disabled : job.Late ? text.Late : string.Empty;
            rows.Add(new MailRow
            {
                Label = await RenderTextAsync(text.JobLabel, new() { ["name"] = job.Name, ["agent"] = job.AgentName }),
                Value = await RenderTextAsync(text.Job, new()
                {
                    ["succeeded"] = job.RunsSucceeded.ToString(CultureInfo.InvariantCulture),
                    ["failed"] = job.RunsFailed.ToString(CultureInfo.InvariantCulture),
                    ["added"] = FormatBytes(job.DataAddedBytes, comma),
                    ["lastSuccess"] = job.LastSuccessAt is { } last ? FormatTime(last) : units["never"],
                    ["state"] = state,
                }),
            });
        }

        foreach (var destination in report.Destinations)
        {
            rows.Add(new MailRow
            {
                Label = destination.Name,
                Value = await RenderTextAsync(destination.UsedPercent is null ? text.DestinationNoQuota : text.Destination, new()
                {
                    ["stored"] = FormatBytes(destination.StoredBytes, comma),
                    ["percent"] = destination.UsedPercent?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                }),
            });
        }

        foreach (var anomaly in report.Anomalies)
        {
            rows.Add(new MailRow
            {
                Label = await RenderTextAsync(text.AnomalyLabel, new() { ["job"] = anomaly.JobName }),
                Value = await AnomalyDetailAsync(anomaly.Metric, anomaly.Value, anomaly.Usual, anomaly.Ratio, messages, comma),
            });
        }

        if (report.Actions.Count == 0)
        {
            rows.Add(new MailRow { Label = text.ActionLabel, Value = text.NoAction });
        }

        foreach (var action in report.Actions)
        {
            rows.Add(new MailRow
            {
                Label = text.ActionLabel,
                Value = await RenderTextAsync(text.Actions[ActionKey(action.Kind)], new() { ["subject"] = action.Subject }),
            });
        }
    }

    private static string ActionKey(ReportActionKind kind) => kind switch
    {
        ReportActionKind.AgentOffline => "agentOffline",
        ReportActionKind.JobFailing => "jobFailing",
        ReportActionKind.JobLate => "jobLate",
        ReportActionKind.QuotaNearlyFull => "quotaNearlyFull",
        _ => "checkAnomaly",
    };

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
            case NotificationEvent.Anomaly:
                Add("job", model.JobName);
                Add("agent", model.AgentName);
                Add("finished", model.FinishedAt is { } at ? FormatTime(at) : null);
                if (model.AnomalyMetric is { } metric)
                {
                    Add("value", FormatMetric(metric, model.AnomalyValue ?? 0, units, comma));
                    Add("usual", FormatMetric(metric, model.AnomalyUsual ?? 0, units, comma));
                }

                return;
            case NotificationEvent.WeeklyReport:
                // Written by AddReportRowsAsync.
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
            NotificationEvent.Anomaly when single && model.JobId is { } jobId => $"jobs/{jobId:D}",
            NotificationEvent.Anomaly => "jobs",
            NotificationEvent.WeeklyReport => string.Empty,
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

    private static TemplateOptions CreateTemplateOptions()
    {
        // The wording of messages.*.json only sees a dictionary of strings.
        var options = new TemplateOptions();
        options.MemberAccessStrategy.MemberNameStrategy = MemberNameStrategies.CamelCase;
        return options;
    }

    private static DefaultTemplates LoadDefaults() => new(
        new DefaultTemplate("{{ subject }}", Parse("{{ subject }}", "subject")),
        ParseResource("layout.html.liquid"),
        ParseResource("layout.txt.liquid"),
        ParseResource("chat.txt.liquid"));

    private static DefaultTemplate ParseResource(string name)
    {
        var source = ReadResource(name);
        return new DefaultTemplate(source, Parse(source, name));
    }

    private static IFluidTemplate Parse(string source, string name) =>
        TemplateSandbox.TryParse(source, out var template) is { } error
            ? throw new InvalidOperationException($"The default template {name} is not valid: {error}")
            : template!;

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

    private sealed record DefaultTemplate(string Source, IFluidTemplate Template);

    private sealed record DefaultTemplates(DefaultTemplate Subject, DefaultTemplate Html, DefaultTemplate Text, DefaultTemplate Chat);

    private sealed record Messages(
        Dictionary<string, KindText> Kinds,
        GroupedText Grouped,
        Dictionary<string, string> Labels,
        Dictionary<string, string> Units,
        Dictionary<string, string> RecoveredFrom,
        Dictionary<string, string> Anomaly,
        ReportText Report);

    private sealed record ReportText(
        string AgentLabel,
        string AgentOnline,
        string AgentOffline,
        string JobLabel,
        string Job,
        string Late,
        string Disabled,
        string Destination,
        string DestinationNoQuota,
        string AnomalyLabel,
        string ActionLabel,
        Dictionary<string, string> Actions,
        string NoAction);

    private sealed record KindText(string Status, string Subject, string Title, string Intro);

    private sealed record GroupedText(string Subject, string Intro);
}

/// <summary>A message written by a template: the subject and the HTML for an e-mail only.</summary>
internal sealed record RenderedTemplate(string? Subject, string? Html, string Text);

/// <summary>
/// What the templates can read; nothing else is reachable from a template (<see cref="TemplateSandbox"/>). Strings and
/// lists only: <see cref="Items"/> carries the raw data of each occurrence, already written as text.
/// </summary>
internal sealed class MailView
{
    public string Lang { get; init; } = "fr";

    /// <summary>The event's name, as in the API (<c>runFailed</c>...).</summary>
    public string Event { get; init; } = string.Empty;

    /// <summary>1, or the number of occurrences of a burst grouped in the message.</summary>
    public int Count { get; init; } = 1;

    /// <summary>The name of the channel, for a test sent from a channel; empty otherwise.</summary>
    public string Channel { get; init; } = string.Empty;

    public IReadOnlyList<TemplateItem> Items { get; init; } = [];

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

/// <summary>One occurrence as a template reads it; an absent value is an empty string.</summary>
internal sealed class TemplateItem
{
    public string Job { get; init; } = string.Empty;

    public string Agent { get; init; } = string.Empty;

    public string Destination { get; init; } = string.Empty;

    public string Started { get; init; } = string.Empty;

    public string Finished { get; init; } = string.Empty;

    public string Duration { get; init; } = string.Empty;

    public string Added { get; init; } = string.Empty;

    public string Processed { get; init; } = string.Empty;

    /// <summary>Always cleaned of credentials (S12).</summary>
    public string Error { get; init; } = string.Empty;

    public string LastSuccess { get; init; } = string.Empty;

    public string LateAfter { get; init; } = string.Empty;

    public string LastSeen { get; init; } = string.Empty;

    public string Expires { get; init; } = string.Empty;

    public string UsedPercent { get; init; } = string.Empty;

    public string ThresholdPercent { get; init; } = string.Empty;

    public string Snapshots { get; init; } = string.Empty;

    public string EffectiveAt { get; init; } = string.Empty;

    /// <summary>For a recovery: « a failure » or « being late », in the message's language.</summary>
    public string RecoveredFrom { get; init; } = string.Empty;

    /// <summary>For an anomaly: <c>dataAdded</c> or <c>duration</c>, the unusual value, the usual one and the ratio.</summary>
    public string Metric { get; init; } = string.Empty;

    public string Value { get; init; } = string.Empty;

    public string Usual { get; init; } = string.Empty;

    public string Ratio { get; init; } = string.Empty;
}
