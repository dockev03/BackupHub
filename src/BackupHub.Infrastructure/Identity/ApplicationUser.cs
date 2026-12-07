using Microsoft.AspNetCore.Identity;

namespace BackupHub.Infrastructure.Identity;

/// <summary>UI account (DATA-MODEL.md, User). <c>TwoFactorEnabled</c> must be true for any access outside 2FA enrolment.</summary>
public sealed class ApplicationUser : IdentityUser<Guid>
{
    public const int DisplayNameMaxLength = 128;

    /// <summary>Owning tenant (S19). Set from the tenant context when the account is created, never changed.</summary>
    public Guid TenantId { get; set; }

    public string? DisplayName { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? LastLoginAt { get; set; }
}
