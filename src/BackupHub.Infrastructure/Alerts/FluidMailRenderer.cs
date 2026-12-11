using System.Globalization;
using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json;
using BackupHub.Application.Alerts;
using BackupHub.Application.Branding;
using BackupHub.Domain.Alerts;
using Fluid;
using Microsoft.Extensions.Options;

namespace BackupHub.Infrastructure.Alerts;

/// <summary>
/// Writes the alert mails with Fluid (Liquid, no code execution): a layout in HTML and one in plain text, and the
/// wording of each kind in the instance's language (<c>messages.fr.json</c>, <c>messages.en.json</c>). The templates see
/// only <see cref="MailView"/> and <see cref="MailRow"/>. The product name, accent colour, footer and support address
/// come from the brand; nothing about the brand is written in a template.
/// </summary>
internal sealed class FluidMailRenderer(IBrandProvider brand, IOptions<AlertsOptions> options) : IMailRenderer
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

    public async Task<OutgoingMail> RenderAsync(MailKind kind, MailModel model, IReadOnlyList<string> recipients, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(recipients);
        var document = (await brand.GetAsync(cancellationToken)).Brand;
        var locale = document.DefaultLocale.StartsWith("en", StringComparison.OrdinalIgnoreCase) ? "en" : "fr";
        // The server may run with invariant globalization (no culture data): numbers and dates are written by hand.
        var comma = locale == "fr";
        var messages = LoadMessages(locale);
        var key = KindKey(kind);
        var text = messages.Kinds[key];
        var labels = messages.Labels;
        var units = messages.Units;

        var delay = model.LateAfterMinutes is { } minutes ? FormatSpan(TimeSpan.FromMinutes(minutes), units) : string.Empty;
        var scope = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["productName"] = document.ProductName,
            ["job"] = model.JobName ?? string.Empty,
            ["agent"] = model.AgentName ?? string.Empty,
            ["delay"] = delay,
        };
        var subject = (await RenderTextAsync(text.Subject, scope)).ReplaceLineEndings(" ");

        var rows = new List<MailRow>();
        void Add(string labelKey, string? value)
        {
            if (!string.IsNullOrEmpty(value))
            {
                rows.Add(new MailRow { Label = labels[labelKey], Value = value });
            }
        }

        Add("job", model.JobName);
        Add("agent", model.AgentName);
        Add("started", model.StartedAt is { } started ? FormatTime(started) : null);
        Add("finished", model.FinishedAt is { } finished ? FormatTime(finished) : null);
        Add("duration", model.DurationMs is { } ms ? FormatSpan(TimeSpan.FromMilliseconds(ms), units) : null);
        Add("added", model.DataAddedBytes is { } added ? FormatBytes(added, comma) : null);
        Add("processed", model.TotalBytesProcessed is { } processed ? FormatBytes(processed, comma) : null);
        if (kind == MailKind.JobLate)
        {
            Add("lastSuccess", model.LastSuccessAt is { } last ? FormatTime(last) : units["never"]);
            Add("lateAfter", delay);
        }

        Add("error", model.Error);

        var view = new MailView
        {
            Lang = locale,
            Subject = subject,
            ProductName = document.ProductName,
            Accent = Safe(document.Theme.Accent, "#F26A2E"),
            AccentForeground = Safe(document.Theme.AccentForeground, "#FFFFFF"),
            StatusLabel = text.Status,
            StatusColor = kind switch
            {
                MailKind.RunFailed => Danger,
                MailKind.RunSucceeded or MailKind.JobRecovered => Success,
                MailKind.JobLate => Warning,
                _ => Neutral,
            },
            Title = await RenderTextAsync(text.Title, scope),
            Intro = await RenderTextAsync(text.Intro, scope),
            Rows = rows,
            Link = LinkFor(model),
            LinkLabel = await RenderTextAsync(labels["open"], scope),
            Footer = document.Footer,
            SupportEmail = document.SupportEmail,
        };

        var layouts = LayoutCache.Value;
        var html = await RenderLayoutAsync(layouts.Html, view, HtmlEncoder.Default);
        var plain = await RenderLayoutAsync(layouts.Text, view, NullEncoder.Default);
        return new OutgoingMail(recipients, subject, html, plain);
    }

    private string LinkFor(MailModel model)
    {
        if (options.Value.PublicUrl is not { } baseUrl || model.JobId is not { } jobId)
        {
            return string.Empty;
        }

        var path = $"runs?job={jobId:D}" + (model.RunId is { } runId ? $"&run={runId:D}" : string.Empty);
        return new Uri(new Uri(baseUrl.AbsoluteUri.TrimEnd('/') + "/"), path).AbsoluteUri;
    }

    private static string KindKey(MailKind kind) => kind switch
    {
        MailKind.RunFailed => "failed",
        MailKind.RunSucceeded => "succeeded",
        MailKind.JobLate => "late",
        MailKind.JobRecovered => "recovered",
        _ => "test",
    };

    /// <summary>A colour from the brand goes into an attribute: only a plain hexadecimal colour is let through.</summary>
    private static string Safe(string color, string fallback) =>
        color.Length is 4 or 7 && color[0] == '#' && color.Skip(1).All(char.IsAsciiHexDigit) ? color : fallback;

    private static async Task<string> RenderTextAsync(string source, Dictionary<string, string> scope)
    {
        if (!Parser.TryParse(source, out var template, out var error))
        {
            throw new InvalidOperationException("A mail text is not valid Liquid: " + error);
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
        using var stream = typeof(FluidMailRenderer).Assembly.GetManifestResourceStream("alerts/templates/" + name)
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
                    ?? throw new InvalidOperationException("The mail wording is empty.");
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

    private sealed record Messages(Dictionary<string, KindText> Kinds, Dictionary<string, string> Labels, Dictionary<string, string> Units);

    private sealed record KindText(string Status, string Subject, string Title, string Intro);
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
