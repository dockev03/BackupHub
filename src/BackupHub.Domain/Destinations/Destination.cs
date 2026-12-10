using System.Security.Cryptography;
using System.Text;

namespace BackupHub.Domain.Destinations;

/// <summary>
/// Where a tenant's backups go (Google Drive in v1). It holds the OAuth client and, once authorised, the token, both
/// encrypted together in <see cref="EncryptedRcloneConfig"/>. Nothing outside the destination adapter knows what is
/// inside (F10).
/// </summary>
public sealed class Destination
{
    public const int NameMaxLength = 64;
    public const int RootFolderMaxLength = 128;
    public const string DefaultRootFolder = "BackupHub";
    public const int CredentialMaxLength = 256;

    private Destination()
    {
    }

    public Guid Id { get; private init; }

    public Guid TenantId { get; private init; }

    public string Name { get; private set; } = string.Empty;

    public DestinationType Type { get; private init; }

    /// <summary>Folder of the Drive that holds the repositories, without a leading or trailing slash.</summary>
    public string RootFolder { get; private set; } = DefaultRootFolder;

    public DestinationStatus Status { get; private set; }

    /// <summary>Data Protection payload of the OAuth client and token (JSON). Never sent by an API.</summary>
    public string EncryptedRcloneConfig { get; private set; } = string.Empty;

    /// <summary>SHA-256 of the nonce of the authorisation in progress: one use only (ADR-0016).</summary>
    public string? OAuthNonceHash { get; private set; }

    public DateTimeOffset CreatedAt { get; private init; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>A name is trimmed, from 1 to <see cref="NameMaxLength"/> characters, without control characters.</summary>
    public static bool TryNormalizeName(string? name, out string normalized, out string error)
    {
        normalized = name?.Trim() ?? string.Empty;
        if (normalized.Length is 0 or > NameMaxLength)
        {
            error = $"Between 1 and {NameMaxLength} characters.";
            return false;
        }

        if (normalized.Any(char.IsControl))
        {
            error = "No control characters.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    /// <summary>
    /// Null or empty gives <see cref="DefaultRootFolder"/>. Otherwise a relative path made of non-empty segments:
    /// no leading or trailing slash, no <c>.</c> or <c>..</c>, no backslash, colon or control character.
    /// </summary>
    public static bool TryNormalizeRootFolder(string? folder, out string normalized, out string error)
    {
        normalized = string.IsNullOrWhiteSpace(folder) ? DefaultRootFolder : folder.Trim();
        error = string.Empty;
        if (normalized.Length > RootFolderMaxLength)
        {
            error = $"At most {RootFolderMaxLength} characters.";
            return false;
        }

        if (normalized.Any(c => char.IsControl(c) || c is '\\' or ':'))
        {
            error = "No control character, backslash or colon.";
            return false;
        }

        if (normalized.Split('/').Any(segment => segment.Length == 0 || segment is "." or ".." || segment != segment.Trim()))
        {
            error = "A relative path without empty, '.' or '..' segments.";
            return false;
        }

        return true;
    }

    /// <summary>An OAuth client id or secret: trimmed, 1 to <see cref="CredentialMaxLength"/> characters, no white space inside.</summary>
    public static bool TryNormalizeClientCredential(string? value, string label, out string normalized, out string error)
    {
        normalized = value?.Trim() ?? string.Empty;
        if (normalized.Length is 0 or > CredentialMaxLength)
        {
            error = $"The {label} must have between 1 and {CredentialMaxLength} characters.";
            return false;
        }

        if (normalized.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
        {
            error = $"The {label} must not contain spaces or control characters.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    /// <exception cref="ArgumentException">The name or the folder is not valid: validate with the <c>TryNormalize</c> methods first.</exception>
    public static Destination Create(Guid id, string name, string? rootFolder, string encryptedRcloneConfig, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrEmpty(encryptedRcloneConfig);
        var destination = new Destination
        {
            Id = id,
            Type = DestinationType.GoogleDrive,
            Status = DestinationStatus.Pending,
            EncryptedRcloneConfig = encryptedRcloneConfig,
            CreatedAt = now.ToUniversalTime(),
        };
        destination.Update(name, rootFolder, now);
        return destination;
    }

    /// <exception cref="ArgumentException">The name or the folder is not valid.</exception>
    public void Update(string name, string? rootFolder, DateTimeOffset now)
    {
        if (!TryNormalizeName(name, out var normalizedName, out var nameError))
        {
            throw new ArgumentException(nameError, nameof(name));
        }

        if (!TryNormalizeRootFolder(rootFolder, out var normalizedFolder, out var folderError))
        {
            throw new ArgumentException(folderError, nameof(rootFolder));
        }

        Name = normalizedName;
        RootFolder = normalizedFolder;
        UpdatedAt = now.ToUniversalTime();
    }

    /// <summary>Replaces the encrypted client and token. A pending authorisation no longer applies.</summary>
    public void SetConfiguration(string encryptedRcloneConfig, bool connected, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrEmpty(encryptedRcloneConfig);
        EncryptedRcloneConfig = encryptedRcloneConfig;
        Status = connected ? DestinationStatus.Connected : DestinationStatus.Pending;
        OAuthNonceHash = null;
        UpdatedAt = now.ToUniversalTime();
    }

    /// <summary>Remembers the nonce of the authorisation just started, replacing any earlier one.</summary>
    public void BeginAuthorization(string nonceHash, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrEmpty(nonceHash);
        OAuthNonceHash = nonceHash;
        UpdatedAt = now.ToUniversalTime();
    }

    /// <summary>
    /// True once, for the nonce started last. Any attempt clears it, right or wrong: a replayed or guessed
    /// <c>state</c> burns the authorisation and the administrator starts again.
    /// </summary>
    public bool TryConsumeAuthorization(string nonceHash)
    {
        ArgumentNullException.ThrowIfNull(nonceHash);
        var expected = OAuthNonceHash;
        OAuthNonceHash = null;
        return expected is not null
            && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(nonceHash));
    }
}
