using System.Globalization;
using System.Text.Json;

namespace BackupHub.Domain.Destinations;

/// <summary>
/// Reads a token pasted by an administrator: the JSON object alone, or the whole output of
/// <c>rclone authorize "drive" ...</c> (the object sits between "Paste the following into your remote machine" and
/// "End paste"). Everything is checked: this text comes from a browser form (S19, S5).
/// </summary>
public static class RcloneTokenParser
{
    /// <summary>The longest text accepted, in characters. A real token is well under 2 KiB.</summary>
    public const int MaxInputLength = 16 * 1024;

    private const int MaxValueLength = 4096;

    public static bool TryParse(string? text, DateTimeOffset now, out RcloneToken? token, out string error)
    {
        token = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "Paste the token printed by rclone authorize.";
            return false;
        }

        if (text.Length > MaxInputLength)
        {
            error = $"The text is too long (at most {MaxInputLength} characters).";
            return false;
        }

        var start = text.IndexOf('{', StringComparison.Ordinal);
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            error = "No JSON token found.";
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(text.AsMemory(start, end - start + 1));
            return TryRead(document.RootElement, now, out token, out error);
        }
        catch (JsonException)
        {
            error = "The token is not valid JSON.";
            return false;
        }
    }

    private static bool TryRead(JsonElement root, DateTimeOffset now, out RcloneToken? token, out string error)
    {
        token = null;
        if (root.ValueKind != JsonValueKind.Object)
        {
            error = "The token must be a JSON object.";
            return false;
        }

        if (!TryReadString(root, "access_token", required: false, out var accessToken, out error)
            || !TryReadString(root, "refresh_token", required: true, out var refreshToken, out error)
            || !TryReadString(root, "token_type", required: false, out var tokenType, out error))
        {
            return false;
        }

        if (tokenType.Length == 0)
        {
            tokenType = RcloneToken.DefaultTokenType;
        }
        else if (!string.Equals(tokenType, RcloneToken.DefaultTokenType, StringComparison.OrdinalIgnoreCase))
        {
            error = "Only Bearer tokens are supported.";
            return false;
        }

        if (!TryReadExpiry(root, accessToken.Length == 0, now, out var expiry, out error))
        {
            return false;
        }

        token = new RcloneToken(accessToken, RcloneToken.DefaultTokenType, refreshToken, expiry);
        error = string.Empty;
        return true;
    }

    private static bool TryReadString(JsonElement root, string name, bool required, out string value, out string error)
    {
        value = string.Empty;
        error = string.Empty;
        if (!root.TryGetProperty(name, out var property) || property.ValueKind == JsonValueKind.Null)
        {
            if (!required)
            {
                return true;
            }

            error = $"The token has no {name}.";
            return false;
        }

        if (property.ValueKind != JsonValueKind.String)
        {
            error = $"{name} must be a string.";
            return false;
        }

        var text = property.GetString()!.Trim();
        if (text.Length > MaxValueLength || text.Any(char.IsControl))
        {
            error = $"{name} is not valid.";
            return false;
        }

        if (required && text.Length == 0)
        {
            error = $"The token has no {name}.";
            return false;
        }

        value = text;
        return true;
    }

    /// <summary>
    /// Without an access token the expiry is in the past, so that rclone refreshes at once: a zero expiry would mean
    /// "never expires" to it.
    /// </summary>
    private static bool TryReadExpiry(JsonElement root, bool noAccessToken, DateTimeOffset now, out DateTimeOffset expiry, out string error)
    {
        error = string.Empty;
        expiry = DateTimeOffset.UnixEpoch;
        if (root.TryGetProperty("expiry", out var property) && property.ValueKind != JsonValueKind.Null)
        {
            if (property.ValueKind != JsonValueKind.String
                || !DateTimeOffset.TryParse(property.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out expiry))
            {
                error = "expiry must be an RFC 3339 date.";
                return false;
            }

            return true;
        }

        expiry = noAccessToken ? DateTimeOffset.UnixEpoch : now;
        return true;
    }
}
