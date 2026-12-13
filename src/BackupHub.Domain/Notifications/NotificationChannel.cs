using BackupHub.Domain.Alerts;

namespace BackupHub.Domain.Notifications;

/// <summary>Where a notification goes (F30, F31).</summary>
public enum ChannelType
{
    /// <summary>The tenant's SMTP server (Administration > E-mail), to the channel's or the rule's recipients.</summary>
    Email,

    /// <summary>A POST of the documented JSON (<c>docs/NOTIFICATIONS.md</c>) to any URL.</summary>
    Webhook,
    Discord,
    Slack,
    Telegram,
    Ntfy,

    /// <summary>A push monitor: <c>status=up</c> on success, <c>status=down</c> on failure (F31).</summary>
    UptimeKuma,

    /// <summary>A check: the ping URL on success, <c>/fail</c> on failure (F31).</summary>
    Healthchecks,
}

/// <summary>What a channel keeps in clear: nothing in it gives access to anything.</summary>
public sealed record ChannelSettings(IReadOnlyList<string> Recipients, string? ChatId)
{
    public static readonly ChannelSettings Empty = new([], null);
}

/// <summary>
/// What a channel keeps encrypted (S12): the URL (a webhook URL is a credential, a push URL or a ntfy topic is one) and
/// the token. Never returned by the API, never logged.
/// </summary>
public sealed record ChannelSecrets(string? Url, string? Token)
{
    public static readonly ChannelSecrets Empty = new(null, null);

    public sealed override string ToString() => "ChannelSecrets { *** }";
}

/// <summary>A channel as received from the API. On an update, an absent URL or token keeps the current one.</summary>
public sealed record NotificationChannelInput(
    string? Type,
    string? Name,
    bool? Enabled,
    IReadOnlyList<string?>? Recipients,
    string? ChatId,
    string? Url,
    string? Token,
    bool? ClearToken);

/// <summary>
/// A notification channel of the tenant (F30, F31). The settings are in clear; the secrets are stored encrypted by the
/// infrastructure in <see cref="ProtectedSecrets"/>. The default e-mail channel (<see cref="IsDefault"/>) carries the
/// alerts set in the job editor (F36) and cannot be deleted.
/// </summary>
public sealed class NotificationChannel
{
    public const int NameMaxLength = 100;
    public const int UrlMaxLength = 2048;
    public const int TokenMaxLength = 256;
    public const int ChatIdMaxLength = 64;

    private NotificationChannel()
    {
    }

    public Guid Id { get; private init; }

    public Guid TenantId { get; private init; }

    public ChannelType Type { get; private init; }

    public string Name { get; private set; } = string.Empty;

    public bool Enabled { get; private set; }

    public bool IsDefault { get; private init; }

    public ChannelSettings Settings { get; private set; } = ChannelSettings.Empty;

    /// <summary>The <see cref="ChannelSecrets"/> encrypted by the infrastructure; null when the channel has none.</summary>
    public string? ProtectedSecrets { get; private set; }

    /// <summary>The host of the URL, shown so that the administrator recognises the channel; never the path.</summary>
    public string? UrlHost { get; private set; }

    /// <summary>Whether the secrets hold a token (shown by the API, the token itself never).</summary>
    public bool HasToken { get; private set; }

    public DateTimeOffset CreatedAt { get; private init; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>The channels that ping a monitor for one job (F31) instead of sending a message.</summary>
    public static bool IsPing(ChannelType type) => type is ChannelType.UptimeKuma or ChannelType.Healthchecks;

    public static string TypeName(ChannelType type) => type switch
    {
        ChannelType.Email => "email",
        ChannelType.Webhook => "webhook",
        ChannelType.Discord => "discord",
        ChannelType.Slack => "slack",
        ChannelType.Telegram => "telegram",
        ChannelType.Ntfy => "ntfy",
        ChannelType.UptimeKuma => "uptimeKuma",
        _ => "healthchecks",
    };

    public static bool TryParseType(string? name, out ChannelType type)
    {
        foreach (var candidate in Enum.GetValues<ChannelType>())
        {
            if (string.Equals(TypeName(candidate), name, StringComparison.Ordinal))
            {
                type = candidate;
                return true;
            }
        }

        type = default;
        return false;
    }

    public static NotificationChannel Create(Guid id, ChannelType type, string name, bool enabled, ChannelSettings settings, string? protectedSecrets, string? urlHost, bool hasToken, DateTimeOffset now) =>
        new()
        {
            Id = id,
            Type = type,
            Name = name,
            Enabled = enabled,
            Settings = settings,
            ProtectedSecrets = protectedSecrets,
            UrlHost = urlHost,
            HasToken = hasToken,
            CreatedAt = now.ToUniversalTime(),
            UpdatedAt = now.ToUniversalTime(),
        };

    /// <summary>The e-mail channel created for the job alerts (F36) when the tenant has none.</summary>
    public static NotificationChannel CreateDefaultEmail(Guid id, string name, DateTimeOffset now) =>
        new()
        {
            Id = id,
            Type = ChannelType.Email,
            Name = name,
            Enabled = true,
            IsDefault = true,
            CreatedAt = now.ToUniversalTime(),
            UpdatedAt = now.ToUniversalTime(),
        };

    public void Update(string name, bool enabled, ChannelSettings settings, string? protectedSecrets, string? urlHost, bool hasToken, DateTimeOffset now)
    {
        HasToken = hasToken;
        Name = name;
        Enabled = enabled;
        Settings = settings;
        ProtectedSecrets = protectedSecrets;
        UrlHost = urlHost;
        UpdatedAt = now.ToUniversalTime();
    }

    /// <summary>
    /// Validates an input against the channel's type. <paramref name="current"/>: the secrets in force, kept where the
    /// input leaves them out (null on a creation).
    /// </summary>
    /// <param name="errors">Field to messages, empty when valid.</param>
    public static bool TryValidate(
        ChannelType type,
        NotificationChannelInput input,
        ChannelSecrets? current,
        out string name,
        out ChannelSettings settings,
        out ChannelSecrets secrets,
        out Dictionary<string, string[]> errors)
    {
        ArgumentNullException.ThrowIfNull(input);
        errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        settings = ChannelSettings.Empty;
        secrets = ChannelSecrets.Empty;
        name = input.Name?.Trim() ?? string.Empty;
        if (name.Length is 0 or > NameMaxLength || name.Any(char.IsControl))
        {
            errors["name"] = [$"1 to {NameMaxLength} characters, without control characters."];
        }

        var recipients = new List<string>();
        foreach (var raw in input.Recipients ?? [])
        {
            var address = raw?.Trim() ?? string.Empty;
            if (!JobAlerts.IsAddress(address))
            {
                errors["recipients"] = ["Each recipient must be a plain e-mail address."];
                break;
            }

            if (!recipients.Contains(address, StringComparer.OrdinalIgnoreCase))
            {
                recipients.Add(address);
            }
        }

        if (recipients.Count > JobAlerts.MaxRecipients)
        {
            errors["recipients"] = [$"At most {JobAlerts.MaxRecipients} recipients."];
        }

        var url = string.IsNullOrWhiteSpace(input.Url) ? current?.Url : input.Url.Trim();
        var token = input.ClearToken == true ? null : string.IsNullOrWhiteSpace(input.Token) ? current?.Token : input.Token.Trim();
        var chatId = string.IsNullOrWhiteSpace(input.ChatId) ? null : input.ChatId.Trim();

        switch (type)
        {
            case ChannelType.Email:
                url = null;
                token = null;
                chatId = null;
                break;
            case ChannelType.Telegram:
                url = null;
                if (token is null || !IsTelegramToken(token))
                {
                    errors["token"] = ["A Telegram bot token (digits, a colon, then at least 20 letters, digits, '_' or '-')."];
                }

                if (chatId is null || !IsChatId(chatId))
                {
                    errors["chatId"] = ["A numeric chat id, or a channel name starting with '@'."];
                }

                break;
            default:
                if (!IsHttpUrl(url))
                {
                    errors["url"] = [$"An absolute http or https URL of at most {UrlMaxLength} characters."];
                }

                if (type != ChannelType.Ntfy)
                {
                    token = null;
                }
                else if (token is not null && (token.Length > TokenMaxLength || token.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))))
                {
                    errors["token"] = [$"At most {TokenMaxLength} characters, without spaces."];
                }

                chatId = null;
                break;
        }

        if (type != ChannelType.Email)
        {
            recipients.Clear();
        }

        if (errors.Count > 0)
        {
            return false;
        }

        settings = new ChannelSettings(recipients, chatId);
        secrets = new ChannelSecrets(url, token);
        return true;
    }

    /// <summary>The host shown for a URL (never its path, which may hold a token).</summary>
    public static string? HostOf(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : null;

    public static bool IsHttpUrl(string? value) =>
        !string.IsNullOrEmpty(value)
        && value.Length <= UrlMaxLength
        && !value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))
        && Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
        && uri.Host.Length > 0
        && string.IsNullOrEmpty(uri.Fragment);

    private static bool IsTelegramToken(string value)
    {
        var colon = value.IndexOf(':', StringComparison.Ordinal);
        return colon is > 0 and <= 20
            && value.Length <= TokenMaxLength
            && value[..colon].All(char.IsAsciiDigit)
            && value.Length - colon - 1 >= 20
            && value[(colon + 1)..].All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
    }

    private static bool IsChatId(string value) =>
        value.Length <= ChatIdMaxLength
        && (value[0] == '@'
            ? value.Length is >= 6 and <= 33 && value[1..].All(c => char.IsAsciiLetterOrDigit(c) || c == '_')
            : (value[0] == '-' ? value[1..] : value) is { Length: > 0 and <= 20 } digits && digits.All(char.IsAsciiDigit));
}
