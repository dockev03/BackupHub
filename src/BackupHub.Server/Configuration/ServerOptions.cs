using System.ComponentModel.DataAnnotations;

namespace BackupHub.Server.Configuration;

/// <summary>Root section <c>BackupHub</c>.</summary>
public sealed class ServerOptions
{
    public const string SectionName = "BackupHub";

    /// <summary>URL the operator uses to reach the UI (links, e-mails). Optional; its host is added to the certificate names.</summary>
    public Uri? PublicUrl { get; set; }

    /// <summary>Folder holding persistent server files (<c>tls/</c>, later <c>keys/</c> and <c>ca/</c>). Relative paths start at the content root.</summary>
    [Required]
    public string DataDirectory { get; set; } = "data";

    /// <summary>Comma-separated IP addresses or CIDR networks of trusted reverse proxies. Empty: no <c>X-Forwarded-*</c> header is honoured.</summary>
    public string TrustedProxies { get; set; } = string.Empty;
}

/// <summary>Section <c>BackupHub:Ui</c>: how Kestrel exposes the UI and the API (ADR-0012).</summary>
public sealed class UiOptions
{
    public const string SectionName = "BackupHub:Ui";

    /// <summary>HTTPS port. Empty disables HTTPS, which is only allowed with <see cref="AllowInsecureHttp"/>.</summary>
    [Range(1, 65535)]
    public int? HttpsPort { get; set; } = 8443;

    /// <summary>HTTP port. Empty disables HTTP. Redirects to HTTPS unless <see cref="AllowInsecureHttp"/> is set.</summary>
    [Range(1, 65535)]
    public int? HttpPort { get; set; } = 8080;

    /// <summary>Serves the application over plain HTTP (trusted network or TLS-terminating proxy only).</summary>
    public bool AllowInsecureHttp { get; set; }

    public UiTlsOptions Tls { get; set; } = new();

    /// <summary>
    /// Longest life of a browser event stream (<c>/api/v1/events</c>). The session is checked when a stream opens:
    /// closing it regularly makes the browser reopen it, so a sign-out or an expired session applies within this delay.
    /// </summary>
    [Range(typeof(TimeSpan), "00:00:01", "01:00:00")]
    public TimeSpan EventsStreamLifetime { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Open browser event streams allowed per user (tabs); one more is refused with 429.</summary>
    [Range(1, 100)]
    public int EventsStreamsPerUser { get; set; } = 5;
}

/// <summary>Section <c>BackupHub:Ui:Tls</c>.</summary>
public sealed class UiTlsOptions
{
    /// <summary>PEM certificate supplied by the operator. Empty: a self-signed certificate is generated in <c>data/tls</c>.</summary>
    public string? CertificatePath { get; set; }

    /// <summary>PEM private key of <see cref="CertificatePath"/>, when it is not in the same file.</summary>
    public string? KeyPath { get; set; }

    /// <summary>Comma-separated IP addresses and DNS names of the generated certificate. Default: the host of <c>PublicUrl</c>, or the local names.</summary>
    public string SubjectAltNames { get; set; } = string.Empty;
}

/// <summary>Section <c>BackupHub:Auth</c>: sessions, lockout and rate limiting of the UI sign-in (S1).</summary>
public sealed class AuthOptions
{
    public const string SectionName = "BackupHub:Auth";

    /// <summary>Sliding lifetime of the session cookie.</summary>
    [Range(typeof(TimeSpan), "00:05:00", "7.00:00:00")]
    public TimeSpan SessionLifetime { get; set; } = TimeSpan.FromHours(8);

    /// <summary>Failed password or second-factor attempts before the account is locked out.</summary>
    [Range(1, 100)]
    public int LockoutMaxFailedAttempts { get; set; } = 5;

    [Range(typeof(TimeSpan), "00:01:00", "1.00:00:00")]
    public TimeSpan LockoutDuration { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>Sign-in and setup requests allowed per client IP address and window.</summary>
    [Range(1, 100_000)]
    public int RateLimitPermitLimit { get; set; } = 10;

    [Range(typeof(TimeSpan), "00:00:01", "01:00:00")]
    public TimeSpan RateLimitWindow { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Minimum password length; no composition rule (NIST SP 800-63B).</summary>
    [Range(8, 128)]
    public int PasswordMinLength { get; set; } = 12;

    /// <summary>Life of an activation link, issued at account creation and second-factor reset (10c-2).</summary>
    [Range(typeof(TimeSpan), "01:00:00", "14.00:00:00")]
    public TimeSpan ActivationLinkLifetime { get; set; } = TimeSpan.FromHours(48);
}

/// <summary>Section <c>BackupHub:Auth:Passkeys</c>: passkeys (WebAuthn) as second factor (10c-1, ADR-0018).</summary>
public sealed class PasskeyOptions
{
    public const string SectionName = "BackupHub:Auth:Passkeys";

    /// <summary>
    /// Domain the passkeys are bound to (WebAuthn relying party id), such as <c>backup.example.com</c>. Empty: the host
    /// name of each request. Never an IP address: browsers refuse passkeys on an address.
    /// </summary>
    [RegularExpression(@"^(?=.{1,253}$)(?![0-9.]+$)[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?(\.[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?)*$")]
    public string? ServerDomain { get; set; }
}

/// <summary>
/// Section <c>BackupHub:DataProtection</c>: certificate protecting the Data Protection key ring at rest (SECURITY.md S5).
/// The certificate is a PKCS#12 file with an RSA private key; it and its password come from outside the data volume
/// (Docker secret, mounted file).
/// </summary>
public sealed class DataProtectionKeyOptions
{
    public const string SectionName = "BackupHub:DataProtection";

    /// <summary>PKCS#12 (.pfx) file whose RSA key encrypts the key ring. Required unless <see cref="AllowUnprotectedKeys"/>.</summary>
    public string? CertificatePath { get; set; }

    /// <summary>Password of <see cref="CertificatePath"/>. Prefer <see cref="CertificatePasswordFile"/>.</summary>
    public string? CertificatePassword { get; set; }

    /// <summary>File holding the password of <see cref="CertificatePath"/> (Docker secret); a final line break is ignored.</summary>
    public string? CertificatePasswordFile { get; set; }

    /// <summary>Certificate replaced by <see cref="CertificatePath"/> (rotation): keys it protects are re-encrypted at startup.</summary>
    public string? PreviousCertificatePath { get; set; }

    public string? PreviousCertificatePassword { get; set; }

    public string? PreviousCertificatePasswordFile { get; set; }

    /// <summary>Stores the key ring unencrypted when no certificate is configured (development only, warned at each start).</summary>
    public bool AllowUnprotectedKeys { get; set; }
}
