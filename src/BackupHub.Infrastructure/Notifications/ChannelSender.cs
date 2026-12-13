using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using BackupHub.Application.Alerts;
using BackupHub.Application.Tenants;
using BackupHub.Domain.Notifications;
using BackupHub.Infrastructure.Alerts;
using BackupHub.Infrastructure.Persistence;
using Microsoft.Extensions.Options;

namespace BackupHub.Infrastructure.Notifications;

/// <summary>
/// Sends one message on one channel (F30, F31): the tenant's SMTP server for an e-mail, an HTTP request otherwise. The
/// formats are those documented in <c>docs/NOTIFICATIONS.md</c>. Nothing here is logged: the URL and the token stay in
/// the request.
/// </summary>
internal sealed class ChannelSender(
    BackupHubDbContext db,
    ITenantDataProtector protector,
    IMailTransport mailTransport,
    NotificationRenderer renderer,
    NotificationHttp http,
    IOptions<NotificationsOptions> options,
    TimeProvider timeProvider)
{
    internal const string SecretsPurpose = "notification-channel";

    /// <summary>Webhook format version, raised on any change that is not an addition.</summary>
    public const int WebhookVersion = 1;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerOptions.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public ChannelSecrets ReadSecrets(NotificationChannel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        return channel.ProtectedSecrets is null
            ? ChannelSecrets.Empty
            : JsonSerializer.Deserialize<ChannelSecrets>(protector.Unprotect(SecretsPurpose, channel.ProtectedSecrets), JsonSerializerOptions.Web) ?? ChannelSecrets.Empty;
    }

    public string? ProtectSecrets(ChannelSecrets secrets)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        return secrets.Url is null && secrets.Token is null
            ? null
            : protector.Protect(SecretsPurpose, JsonSerializer.Serialize(secrets, JsonSerializerOptions.Web));
    }

    /// <param name="testChannelName">Set for « Send a test »: the wording of the test names the channel.</param>
    /// <exception cref="NotificationSendException">The message was not accepted.</exception>
    public async Task SendAsync(
        NotificationChannel channel,
        NotificationEvent notificationEvent,
        IReadOnlyList<NotificationModel> items,
        IReadOnlyList<string> recipients,
        string? testChannelName,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ChannelSecrets secrets;
        try
        {
            secrets = ReadSecrets(channel);
        }
        catch (CryptographicException exception)
        {
            throw new NotificationSendException("secrets_unreadable", permanent: true, exception);
        }

        if (channel.Type == ChannelType.Email)
        {
            await SendMailAsync(notificationEvent, items, recipients, cancellationToken);
            return;
        }

        if (NotificationChannel.IsPing(channel.Type))
        {
            await PingAsync(channel.Type, secrets, notificationEvent, items, testChannelName is not null, cancellationToken);
            return;
        }

        var view = await renderer.BuildAsync(notificationEvent, items, testChannelName, cancellationToken);
        Task<string> ChatAsync(int maxLength) => renderer.RenderChatAsync(view, notificationEvent, maxLength, cancellationToken);
        using var request = channel.Type switch
        {
            ChannelType.Webhook => Post(secrets.Url!, JsonContent.Create(Webhook(notificationEvent, view, items), options: Json)),
            ChannelType.Discord => Post(secrets.Url!, JsonContent.Create(new
            {
                content = await ChatAsync(2000),
                // A job named « @everyone » mentions nobody.
                allowed_mentions = new { parse = Array.Empty<string>() },
            })),
            ChannelType.Slack => Post(secrets.Url!, JsonContent.Create(new { text = SlackEscape(await ChatAsync(3000)) })),
            ChannelType.Telegram => Post(
                // Not a relative URI: the colon of the token would be read as a scheme.
                options.Value.TelegramApiBaseUrl.AbsoluteUri.TrimEnd('/') + $"/bot{secrets.Token}/sendMessage",
                // No parse mode: the text is shown as it is, nothing in it is markup.
                JsonContent.Create(new { chat_id = channel.Settings.ChatId, text = await ChatAsync(4000), disable_web_page_preview = true })),
            _ => Ntfy(secrets, view, await ChatAsync(4000)),
        };
        await http.SendAsync(request, cancellationToken);
    }

    private async Task SendMailAsync(NotificationEvent notificationEvent, IReadOnlyList<NotificationModel> items, IReadOnlyList<string> recipients, CancellationToken cancellationToken)
    {
        if (recipients.Count == 0)
        {
            throw new NotificationSendException("no_recipient", permanent: true);
        }

        SmtpConnection? connection;
        try
        {
            connection = await EmailConnection.LoadAsync(db, protector, cancellationToken);
        }
        catch (CryptographicException exception)
        {
            throw new NotificationSendException("smtp_not_configured", permanent: true, exception);
        }

        if (connection is null)
        {
            // No server to send with: a mail sent days after the event would only mislead.
            throw new NotificationSendException("smtp_not_configured", permanent: true);
        }

        var mail = await renderer.RenderAsync(notificationEvent, items, recipients, cancellationToken);
        try
        {
            await mailTransport.SendAsync(connection, mail, cancellationToken);
        }
        catch (MailSendException exception)
        {
            throw new NotificationSendException(exception.Message, exception.Permanent, exception);
        }
    }

    /// <summary>Uptime Kuma: <c>status=up|down</c> and a short message; Healthchecks: the URL, or <c>/fail</c> (F31).</summary>
    private async Task PingAsync(ChannelType type, ChannelSecrets secrets, NotificationEvent notificationEvent, IReadOnlyList<NotificationModel> items, bool test, CancellationToken cancellationToken)
    {
        var failed = notificationEvent == NotificationEvent.RunFailed;
        var model = items[0];
        var message = test ? "test" : failed ? NotificationText.Clean(model.Error, 200) ?? "failed" : "OK";
        HttpRequestMessage request;
        if (type == ChannelType.UptimeKuma)
        {
            var builder = new UriBuilder(secrets.Url!);
            var kept = (builder.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
                .Where(p => !p.StartsWith("status=", StringComparison.Ordinal) && !p.StartsWith("msg=", StringComparison.Ordinal) && !p.StartsWith("ping=", StringComparison.Ordinal));
            var ping = model.DurationMs is { } ms ? ms.ToString(CultureInfo.InvariantCulture) : string.Empty;
            builder.Query = string.Join('&', kept.Append("status=" + (failed ? "down" : "up")).Append("msg=" + Uri.EscapeDataString(message)).Append("ping=" + ping));
            request = new HttpRequestMessage(HttpMethod.Get, builder.Uri);
        }
        else
        {
            var url = secrets.Url!.TrimEnd('/') + (failed ? "/fail" : string.Empty);
            request = Post(url, new StringContent(message, Encoding.UTF8, "text/plain"));
        }

        using (request)
        {
            await http.SendAsync(request, cancellationToken);
        }
    }

    /// <summary>ntfy: a JSON publication to the server's root, the topic being the last segment of the channel's URL.</summary>
    private static HttpRequestMessage Ntfy(ChannelSecrets secrets, MailView view, string message)
    {
        var uri = new Uri(secrets.Url!);
        var path = uri.AbsolutePath.TrimEnd('/');
        var slash = path.LastIndexOf('/');
        var topic = Uri.UnescapeDataString(path[(slash + 1)..]);
        var root = new UriBuilder(uri) { Path = path[..(slash + 1)], Query = string.Empty }.Uri;
        var request = Post(root.AbsoluteUri, JsonContent.Create(new
        {
            topic,
            title = view.Subject,
            message,
            priority = view.Severity == "danger" ? 4 : 3,
            tags = new[] { view.Severity switch { "danger" => "rotating_light", "success" => "white_check_mark", "warning" => "warning", _ => "information_source" } },
            click = view.Link.Length > 0 ? view.Link : null,
        }, options: Json));
        if (secrets.Token is { } token)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return request;
    }

    private object Webhook(NotificationEvent notificationEvent, MailView view, IReadOnlyList<NotificationModel> items) => new
    {
        version = WebhookVersion,
        @event = NotificationEvents.Name(notificationEvent),
        severity = view.Severity,
        productName = view.ProductName,
        subject = view.Subject,
        title = view.Title,
        message = view.Intro,
        link = view.Link.Length > 0 ? view.Link : null,
        sentAt = timeProvider.GetUtcNow(),
        items = items.Select(i => i with { Error = NotificationText.Clean(i.Error) }).ToList(),
    };

    private static HttpRequestMessage Post(string url, HttpContent content) => new(HttpMethod.Post, url) { Content = content };

    /// <summary>Slack reads <c>&amp;</c>, <c>&lt;</c> and <c>&gt;</c> as markup: escaped, a name cannot ping or link.</summary>
    private static string SlackEscape(string text) => text.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal).Replace(">", "&gt;", StringComparison.Ordinal);
}
