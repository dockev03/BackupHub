using System.Globalization;
using System.Text.Json;

namespace BackupHub.Domain.Destinations;

/// <summary>
/// The OAuth token in the shape rclone reads from <c>RCLONE_CONFIG_&lt;NAME&gt;_TOKEN</c>:
/// <c>access_token</c>, <c>token_type</c>, <c>refresh_token</c>, <c>expiry</c>. The refresh token is what matters:
/// rclone renews the access token in memory at each run.
/// </summary>
public sealed record RcloneToken(string AccessToken, string TokenType, string RefreshToken, DateTimeOffset Expiry)
{
    public const string DefaultTokenType = "Bearer";

    /// <summary>The JSON object rclone expects, with an RFC 3339 expiry.</summary>
    public string ToRcloneJson() => JsonSerializer.Serialize(new Dictionary<string, string>
    {
        ["access_token"] = AccessToken,
        ["token_type"] = TokenType,
        ["refresh_token"] = RefreshToken,
        ["expiry"] = Expiry.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture),
    });

    /// <summary>Never shows a token: this type ends up in exceptions and logs by accident.</summary>
    public sealed override string ToString() => "RcloneToken { *** }";
}
