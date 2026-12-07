using BackupHub.Domain.Audit;
using BackupHub.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using AppRoles = BackupHub.Domain.Security.Roles;

namespace BackupHub.Infrastructure.Persistence;

/// <summary>Main EF Core context: Identity tables, then the entities added phase by phase.</summary>
public sealed class BackupHubDbContext(DbContextOptions<BackupHubDbContext> options)
    : IdentityDbContext<ApplicationUser, IdentityRole<Guid>, Guid>(options)
{
    /// <summary>Fixed ids: roles are seeded by the migrations.</summary>
    internal static readonly IReadOnlyDictionary<string, Guid> RoleIds = new Dictionary<string, Guid>
    {
        [AppRoles.Admin] = new("0193a1c0-0000-7000-8000-000000000001"),
        [AppRoles.Viewer] = new("0193a1c0-0000-7000-8000-000000000002"),
    };

    public DbSet<AuditEntry> AuditEntries => Set<AuditEntry>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        base.OnModelCreating(builder);

        builder.Entity<ApplicationUser>(user =>
        {
            user.Property(u => u.DisplayName).HasMaxLength(ApplicationUser.DisplayNameMaxLength);
        });

        builder.Entity<IdentityRole<Guid>>().HasData(AppRoles.All.Select(role => new IdentityRole<Guid>
        {
            Id = RoleIds[role],
            Name = role,
            NormalizedName = role.ToUpperInvariant(),
            ConcurrencyStamp = RoleIds[role].ToString(),
        }));

        builder.Entity<AuditEntry>(audit =>
        {
            audit.ToTable("AuditEntries");
            audit.HasKey(e => e.Id);
            audit.Property(e => e.Id).ValueGeneratedNever();
            audit.Property(e => e.Action).HasConversion<string>().HasMaxLength(64);
            audit.Property(e => e.Target).HasMaxLength(AuditEntry.TargetMaxLength);
            audit.Property(e => e.SourceIp).HasMaxLength(AuditEntry.SourceIpMaxLength);
            audit.Property(e => e.Details).HasColumnType("jsonb");
            audit.HasIndex(e => e.Timestamp);
            audit.HasIndex(e => e.UserId);
        });
    }
}
