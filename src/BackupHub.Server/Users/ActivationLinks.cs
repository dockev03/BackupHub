using System.Buffers.Text;
using System.Security.Cryptography;
using BackupHub.Infrastructure.Identity;

namespace BackupHub.Server.Users;

/// <summary>
/// Activation links (10c-2): 32 random bytes in base64url, shown once to the administrator; only their SHA-256 is
/// stored on the account. Issuing a new link replaces the previous one; using it clears it.
/// </summary>
internal static class ActivationLinks
{
    /// <summary>Longest token accepted from a request: 32 bytes are 43 base64url characters.</summary>
    public const int MaxTokenLength = 64;

    public static string Issue(ApplicationUser user, DateTimeOffset now, TimeSpan lifetime)
    {
        var token = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        user.ActivationTokenHash = Hash(token);
        user.ActivationExpiresAt = now + lifetime;
        return token;
    }

    public static void Clear(ApplicationUser user)
    {
        user.ActivationTokenHash = null;
        user.ActivationExpiresAt = null;
    }

    /// <summary>Lower-case hex SHA-256, the form stored in <see cref="ApplicationUser.ActivationTokenHash"/>.</summary>
    public static string Hash(string token) =>
        Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)));

    public static bool IsWellFormed(string? token) =>
        token is { Length: > 0 and <= MaxTokenLength } && token.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}
