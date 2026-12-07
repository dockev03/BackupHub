using BackupHub.Domain.Audit;
using BackupHub.Domain.Branding;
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

    // Global by design in v1 (ADR-0014): no TenantId, no tenant filter.
    public DbSet<BrandSettings> BrandSettings => Set<BrandSettings>();

    public DbSet<BrandAsset> BrandAssets => Set<BrandAsset>();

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

        builder.Entity<BrandSettings>(brand =>
        {
            brand.ToTable("BrandSettings");
            brand.HasKey(b => b.Id);
            brand.Property(b => b.Id).ValueGeneratedNever();
            brand.Property(b => b.Overrides).HasColumnType("jsonb");
        });

        builder.Entity<BrandAsset>(asset =>
        {
            asset.ToTable("BrandAssets");
            asset.HasKey(a => a.Slot);
            asset.Property(a => a.Slot).HasConversion<string>().HasMaxLength(16).ValueGeneratedNever();
            asset.Property(a => a.ContentType).HasMaxLength(64);
            asset.Property(a => a.Extension).HasMaxLength(8);
            asset.Property(a => a.Data).HasColumnType("bytea");
            asset.Ignore(a => a.FileName);
        });
    }
}
