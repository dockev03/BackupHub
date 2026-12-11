namespace BackupHub.Domain.Alerts;

public enum SmtpSecurity
{
    /// <summary>No encryption: only for a trusted local relay.</summary>
    None,

    /// <summary>Clear connection upgraded with STARTTLS (usually port 587).</summary>
    StartTls,

    /// <summary>TLS from the first byte (usually port 465).</summary>
    SslOnConnect,
}

/// <summary>
/// The SMTP server of a tenant (F36). The password is stored encrypted and never leaves the server: the API says only
/// whether one is set.
/// </summary>
public sealed class EmailSettings
{
    public const int HostMaxLength = 253;
    public const int UserMaxLength = 256;
    public const int NameMaxLength = 64;

    private EmailSettings()
    {
    }

    public Guid TenantId { get; private init; }

    public string Host { get; private set; } = string.Empty;

    public int Port { get; private set; } = 587;

    public SmtpSecurity Security { get; private set; } = SmtpSecurity.StartTls;

    public string? Username { get; private set; }

    /// <summary>Encrypted for the tenant (Data Protection); null when the server needs no sign-in.</summary>
    public string? PasswordProtected { get; private set; }

    public string FromAddress { get; private set; } = string.Empty;

    public string? FromName { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public static bool TryValidate(string? host, int port, string? username, string? fromAddress, string? fromName, out Dictionary<string, string[]> errors)
    {
        errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var trimmedHost = host?.Trim() ?? string.Empty;
        if (trimmedHost.Length is 0 or > HostMaxLength || trimmedHost.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is '/' or '\\' or '@'))
        {
            errors["host"] = ["A host name or an IP address."];
        }

        if (port is < 1 or > 65535)
        {
            errors["port"] = ["Between 1 and 65535."];
        }

        if (username is { Length: > UserMaxLength } || username?.Any(char.IsControl) == true)
        {
            errors["username"] = [$"At most {UserMaxLength} characters, without control characters."];
        }

        if (!JobAlerts.IsAddress(fromAddress?.Trim()))
        {
            errors["fromAddress"] = ["An e-mail address."];
        }

        if (fromName is { Length: > NameMaxLength } || fromName?.Any(char.IsControl) == true)
        {
            errors["fromName"] = [$"At most {NameMaxLength} characters, without control characters."];
        }

        return errors.Count == 0;
    }

    /// <param name="passwordProtected">The new encrypted password; null keeps the current one unless <paramref name="clearPassword"/>.</param>
    public static EmailSettings Create(Guid tenantId) => new() { TenantId = tenantId };

    public void Apply(
        string host,
        int port,
        SmtpSecurity security,
        string? username,
        string? passwordProtected,
        bool clearPassword,
        string fromAddress,
        string? fromName,
        DateTimeOffset now)
    {
        Host = host.Trim();
        Port = port;
        Security = security;
        Username = string.IsNullOrWhiteSpace(username) ? null : username.Trim();
        if (clearPassword || Username is null)
        {
            PasswordProtected = null;
        }
        else if (passwordProtected is not null)
        {
            PasswordProtected = passwordProtected;
        }

        FromAddress = fromAddress.Trim();
        FromName = string.IsNullOrWhiteSpace(fromName) ? null : fromName.Trim();
        UpdatedAt = now.ToUniversalTime();
    }
}
