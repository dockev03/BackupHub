using BackupHub.Application.Tenants;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Branding;
using BackupHub.Domain.Tenants;
using BackupHub.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using AppRoles = BackupHub.Domain.Security.Roles;

namespace BackupHub.Infrastructure.Persistence;

/// <summary>Main EF Core context: Identity tables, then the entities added phase by phase.</summary>
public sealed class BackupHubDbContext(DbContextOptions<BackupHubDbContext> options, ITenantContext tenant)
    : IdentityDbContext<ApplicationUser, IdentityRole<Guid>, Guid>(options)
{
    /// <summary>Fixed ids: roles are seeded by the migrations.</summary>
    internal static readonly IReadOnlyDictionary<string, Guid> RoleIds = new Dictionary<string, Guid>
    {
        [AppRoles.Admin] = new("0193a1c0-0000-7000-8000-000000000001"),
        [AppRoles.Viewer] = new("0193a1c0-0000-7000-8000-000000000002"),
    };

    /// <summary>
    /// Tenant of the current scope, read by the global query filters at each query: closed by default, a query
    /// without a resolved tenant throws (S19).
    /// </summary>
    internal Guid CurrentTenantId => tenant.TenantId;

    /// <summary>Platform-level: tenants themselves are not tenant-owned.</summary>
    public DbSet<Tenant> Tenants => Set<Tenant>();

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
            // User names and e-mails stay unique across the instance (ADR-0014): Identity's own indexes are kept.
            user.HasOne<Tenant>().WithMany().HasForeignKey(u => u.TenantId).OnDelete(DeleteBehavior.Restrict);
            user.HasIndex(u => u.TenantId);
            user.HasQueryFilter(u => u.TenantId == CurrentTenantId);
        });

        builder.Entity<Tenant>(entity =>
        {
            entity.ToTable("Tenants");
            entity.HasKey(t => t.Id);
            entity.Property(t => t.Id).ValueGeneratedNever();
            entity.Property(t => t.Name).HasMaxLength(Tenant.NameMaxLength);
            entity.HasData(new Tenant { Id = Tenant.DefaultId, Name = Tenant.DefaultName, CreatedAt = Tenant.DefaultCreatedAt });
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
            audit.HasOne<Tenant>().WithMany().HasForeignKey(e => e.TenantId).OnDelete(DeleteBehavior.Restrict);
            audit.HasIndex(e => new { e.TenantId, e.Timestamp });
            audit.HasIndex(e => new { e.TenantId, e.UserId });
            // A platform entry (no tenant) is shown to the default tenant in v1.
            audit.HasQueryFilter(e => e.TenantId == CurrentTenantId || (e.TenantId == null && CurrentTenantId == Tenant.DefaultId));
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
