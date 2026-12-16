using Microsoft.AspNetCore.Identity;

namespace BackupHub.Infrastructure.Identity;

/// <summary>UI account (DATA-MODEL.md, User). <c>TwoFactorEnabled</c> must be true for any access outside 2FA enrolment.</summary>
public sealed class ApplicationUser : IdentityUser<Guid>
{
    public const int DisplayNameMaxLength = 128;

    /// <summary>Length of the hex SHA-256 of an activation link.</summary>
    public const int ActivationTokenHashLength = 64;

    /// <summary>Owning tenant (S19). Set from the tenant context when the account is created, never changed.</summary>
    public Guid TenantId { get; set; }

    public string? DisplayName { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? LastLoginAt { get; set; }

    /// <summary>Set by an administrator: the account cannot sign in and its sessions are ended (10c-2).</summary>
    public DateTimeOffset? DisabledAt { get; set; }

    /// <summary>Hex SHA-256 of the pending activation link (creation or second-factor reset); the link itself is shown once.</summary>
    public string? ActivationTokenHash { get; set; }

    public DateTimeOffset? ActivationExpiresAt { get; set; }
}
