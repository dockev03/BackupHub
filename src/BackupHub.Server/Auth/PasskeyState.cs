using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using BackupHub.Server.Configuration;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace BackupHub.Server.Auth;

/// <summary>
/// Keeps the WebAuthn ceremony state (challenge) between the options request and the answer of the browser (10c-1).
/// The state lives in a short, protected, HttpOnly cookie bound to one user and one purpose; it is single use: its
/// nonce is remembered once consumed, so a captured answer cannot be replayed with the same cookie.
/// </summary>
internal sealed class PasskeyState(
    IDataProtectionProvider dataProtection,
    IMemoryCache consumed,
    IOptions<UiOptions> ui,
    TimeProvider time)
{
    public const string SignInPurpose = "sign-in";
    public const string RegistrationPurpose = "registration";

    /// <summary>Same as the WebAuthn timeout given to the browser (Identity's default, 5 minutes).</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    private const string BaseCookieName = "passkey";

    private readonly ITimeLimitedDataProtector _protector = dataProtection.CreateProtector("BackupHub.Auth.PasskeyState.v1").ToTimeLimitedDataProtector();

    public void Write(HttpContext context, string purpose, Guid userId, string? state)
    {
        var payload = new Payload(purpose, userId, Convert.ToHexString(RandomNumberGenerator.GetBytes(16)), state);
        var value = _protector.Protect(JsonSerializer.Serialize(payload), time.GetUtcNow().Add(Lifetime));
        context.Response.Cookies.Append(CookieName, value, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Secure = !ui.Value.AllowInsecureHttp,
            // The __Host- prefix requires the root path.
            Path = "/",
            MaxAge = Lifetime,
            IsEssential = true,
        });
    }

    /// <summary>
    /// Reads and consumes the state written for <paramref name="purpose"/> and <paramref name="userId"/>. False when the
    /// cookie is missing, expired, tampered with, issued for something else or already used. The cookie is deleted.
    /// </summary>
    public bool TryConsume(HttpContext context, string purpose, Guid userId, out string? state)
    {
        state = null;
        var value = context.Request.Cookies[CookieName];
        context.Response.Cookies.Delete(CookieName, new CookieOptions { Path = "/", Secure = !ui.Value.AllowInsecureHttp, SameSite = SameSiteMode.Strict });
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        Payload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<Payload>(_protector.Unprotect(value, out _));
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException)
        {
            return false;
        }

        if (payload is null || payload.Purpose != purpose || payload.UserId != userId || string.IsNullOrEmpty(payload.Nonce))
        {
            return false;
        }

        // One single-instance server (ADR-0009): an in-memory record of used nonces is enough.
        var key = "passkey-state:" + payload.Nonce;
        if (consumed.TryGetValue(key, out _))
        {
            return false;
        }

        consumed.Set(key, true, Lifetime + TimeSpan.FromMinutes(1));
        state = payload.State;
        return true;
    }

    /// <summary>
    /// Browsers offer passkeys only in a secure context and never on an IP address (ADR-0012, ADR-0018): HTTPS, or
    /// <c>localhost</c>, on a host name that matches the configured domain.
    /// </summary>
    public static bool IsAvailable(HttpContext context, PasskeyOptions options)
    {
        var host = context.Request.Host.Host;
        if (string.IsNullOrEmpty(host) || IPAddress.TryParse(host.Trim('[', ']'), out _))
        {
            return false;
        }

        var local = host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);
        if (!context.Request.IsHttps && !local)
        {
            return false;
        }

        return options.ServerDomain is not { Length: > 0 } domain
            || host.Equals(domain, StringComparison.OrdinalIgnoreCase)
            || host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);
    }

    private string CookieName => AuthSetup.CookieName(BaseCookieName, ui.Value);

    private sealed record Payload(string Purpose, Guid UserId, string Nonce, string? State);
}
