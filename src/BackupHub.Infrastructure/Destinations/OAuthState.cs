using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;

namespace BackupHub.Infrastructure.Destinations;

/// <summary>What the <c>state</c> parameter carries (ADR-0016).</summary>
internal sealed record OAuthStatePayload(Guid DestinationId, Guid TenantId, Guid UserId, string Nonce, DateTimeOffset ExpiresAt);

/// <summary>
/// Signs and encrypts the OAuth <c>state</c> with the server's Data Protection keys, and hashes its nonce for the
/// one-use check. The protector is not derived from a tenant: the tenant is inside the payload, and is trusted only
/// after the protector accepted the value.
/// </summary>
internal sealed class OAuthStateProtector(IDataProtectionProvider provider)
{
    private const string Purpose = "BackupHub.DestinationOAuth";

    private readonly IDataProtector _protector = provider.CreateProtector(Purpose);

    public static (string Nonce, string Hash) NewNonce()
    {
        var nonce = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(16));
        return (nonce, Hash(nonce));
    }

    public static string Hash(string nonce) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(nonce)));

    public string Protect(OAuthStatePayload payload) => _protector.Protect(JsonSerializer.Serialize(payload));

    /// <summary>Null when the value is not one this server produced (forged, altered, from other keys) or is malformed.</summary>
    public OAuthStatePayload? Unprotect(string? state)
    {
        if (string.IsNullOrEmpty(state) || state.Length > 2048)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<OAuthStatePayload>(_protector.Unprotect(state));
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException)
        {
            return null;
        }
    }
}
