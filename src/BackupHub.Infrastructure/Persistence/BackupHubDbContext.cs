using System.Text.Json;
using BackupHub.Application.Tenants;
using BackupHub.Domain.Agents;
using BackupHub.Domain.Alerts;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Branding;
using BackupHub.Domain.Databases;
using BackupHub.Domain.Destinations;
using BackupHub.Domain.Jobs;
using BackupHub.Domain.Maintenance;
using BackupHub.Domain.Notifications;
using BackupHub.Domain.Restores;
using BackupHub.Domain.Tenants;
using BackupHub.Domain.Updates;
using BackupHub.Infrastructure.Agents;
using BackupHub.Infrastructure.Identity;
using BackupHub.Infrastructure.Jobs;
using BackupHub.Infrastructure.Maintenance;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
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

    public DbSet<Agent> Agents => Set<Agent>();

    public DbSet<AgentCertificate> AgentCertificates => Set<AgentCertificate>();

    public DbSet<EnrollmentToken> EnrollmentTokens => Set<EnrollmentToken>();

    public DbSet<AgentLabel> AgentLabels => Set<AgentLabel>();

    public DbSet<AgentLabelAssignment> AgentLabelAssignments => Set<AgentLabelAssignment>();

    public DbSet<Destination> Destinations => Set<Destination>();

    public DbSet<BackupJob> BackupJobs => Set<BackupJob>();

    public DbSet<Repository> Repositories => Set<Repository>();

    public DbSet<JobRun> JobRuns => Set<JobRun>();

    public DbSet<RepositoryStats> RepositoryStats => Set<RepositoryStats>();

    public DbSet<DockerDiscovery> DockerDiscoveries => Set<DockerDiscovery>();

    public DbSet<DatabaseInstance> DatabaseInstances => Set<DatabaseInstance>();

    public DbSet<DatabaseRestore> DatabaseRestores => Set<DatabaseRestore>();

    public DbSet<FileRestore> FileRestores => Set<FileRestore>();

    public DbSet<AgentUpdatePackage> AgentUpdatePackages => Set<AgentUpdatePackage>();

    public DbSet<AgentUpdate> AgentUpdates => Set<AgentUpdate>();

    public DbSet<AgentUpdateRollout> AgentUpdateRollouts => Set<AgentUpdateRollout>();

    public DbSet<AgentUpdateRolloutTarget> AgentUpdateRolloutTargets => Set<AgentUpdateRolloutTarget>();

    public DbSet<EmailSettings> EmailSettings => Set<EmailSettings>();

    public DbSet<NotificationChannel> NotificationChannels => Set<NotificationChannel>();

    public DbSet<NotificationRule> NotificationRules => Set<NotificationRule>();

    public DbSet<NotificationDelivery> NotificationDeliveries => Set<NotificationDelivery>();

    public DbSet<NotificationEmission> NotificationEmissions => Set<NotificationEmission>();

    public DbSet<NotificationCondition> NotificationConditions => Set<NotificationCondition>();

    public DbSet<MessageTemplate> MessageTemplates => Set<MessageTemplate>();

    public DbSet<JobTemplate> JobTemplates => Set<JobTemplate>();

    public DbSet<JobAnomaly> JobAnomalies => Set<JobAnomaly>();

    public DbSet<NotificationSettings> NotificationSettings => Set<NotificationSettings>();

    public DbSet<AlertThresholds> AlertThresholds => Set<AlertThresholds>();

    public DbSet<IntegrityCheck> IntegrityChecks => Set<IntegrityCheck>();

    public DbSet<RestoreTest> RestoreTests => Set<RestoreTest>();

    public DbSet<DeletionRequest> DeletionRequests => Set<DeletionRequest>();

    public DbSet<ProtectionSettings> ProtectionSettings => Set<ProtectionSettings>();

    /// <summary>
    /// Identity reads its schema version from the application's <see cref="IdentityOptions"/>. A context built without
    /// the application (design-time factory, migration tests) gets options with the same version 3 (passkey table,
    /// 10c-1), so that every context builds the same model whoever creates it.
    /// </summary>
    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        ArgumentNullException.ThrowIfNull(optionsBuilder);
        if (optionsBuilder.Options.FindExtension<CoreOptionsExtension>()?.ApplicationServiceProvider is null)
        {
            optionsBuilder.UseApplicationServiceProvider(StandaloneServices.Value);
        }
    }

    private static readonly Lazy<IServiceProvider> StandaloneServices = new(() =>
    {
        var services = new ServiceCollection();
        services.Configure<IdentityOptions>(identity => identity.Stores.SchemaVersion = IdentitySchemaVersions.Version3);
        return services.BuildServiceProvider();
    });

    /// <summary>Version 3 adds the passkey table (10c-1).</summary>
    internal static readonly Version IdentitySchemaVersion = IdentitySchemaVersions.Version3;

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
            user.Property(u => u.ActivationTokenHash).HasMaxLength(ApplicationUser.ActivationTokenHashLength).IsFixedLength();
            user.HasIndex(u => u.ActivationTokenHash).IsUnique();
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

        builder.Entity<Agent>(agent =>
        {
            agent.ToTable("Agents");
            agent.HasKey(a => a.Id);
            agent.Property(a => a.Id).ValueGeneratedNever();
            agent.Property(a => a.Name).HasMaxLength(Agent.NameMaxLength);
            agent.Property(a => a.Hostname).HasMaxLength(AgentDescription.HostnameMaxLength);
            agent.Property(a => a.Os).HasMaxLength(16);
            agent.Property(a => a.Arch).HasMaxLength(16);
            agent.Property(a => a.OsVersion).HasMaxLength(AgentDescription.VersionMaxLength);
            agent.Property(a => a.AgentVersion).HasMaxLength(AgentDescription.VersionMaxLength);
            agent.Property(a => a.ResticVersion).HasMaxLength(AgentDescription.VersionMaxLength);
            agent.Property(a => a.RcloneVersion).HasMaxLength(AgentDescription.VersionMaxLength);
            agent.Property(a => a.Status).HasConversion<string>().HasMaxLength(16);
            agent.HasOne<Tenant>().WithMany().HasForeignKey(a => a.TenantId).OnDelete(DeleteBehavior.Restrict);
            agent.HasIndex(a => a.TenantId);
            agent.HasQueryFilter(a => a.TenantId == CurrentTenantId);
        });

        builder.Entity<AgentCertificate>(certificate =>
        {
            certificate.ToTable("AgentCertificates");
            certificate.HasKey(c => c.Id);
            certificate.Property(c => c.Id).ValueGeneratedNever();
            certificate.Property(c => c.Thumbprint).HasMaxLength(AgentCertificate.ThumbprintLength).IsFixedLength();
            certificate.Property(c => c.SerialNumber).HasMaxLength(AgentCertificate.SerialNumberMaxLength);
            certificate.HasOne<Agent>().WithMany().HasForeignKey(c => c.AgentId).OnDelete(DeleteBehavior.Restrict);
            certificate.HasOne<Tenant>().WithMany().HasForeignKey(c => c.TenantId).OnDelete(DeleteBehavior.Restrict);
            certificate.HasIndex(c => c.Thumbprint).IsUnique();
            certificate.HasIndex(c => new { c.TenantId, c.AgentId });
            certificate.HasQueryFilter(c => c.TenantId == CurrentTenantId);
        });

        builder.Entity<EnrollmentToken>(token =>
        {
            token.ToTable("EnrollmentTokens");
            token.HasKey(t => t.Id);
            token.Property(t => t.Id).ValueGeneratedNever();
            token.Property(t => t.TokenHash).HasMaxLength(EnrollmentToken.HashLength).IsFixedLength();
            token.Property(t => t.Label).HasMaxLength(EnrollmentToken.LabelMaxLength);
            // Optimistic check: two concurrent enrolments with the same token cannot both consume it.
            token.Property(t => t.ConsumedAt).IsConcurrencyToken();
            token.HasOne<Agent>().WithMany().HasForeignKey(t => t.ConsumedByAgentId).OnDelete(DeleteBehavior.Restrict);
            token.HasOne<Tenant>().WithMany().HasForeignKey(t => t.TenantId).OnDelete(DeleteBehavior.Restrict);
            token.HasIndex(t => t.TokenHash).IsUnique();
            token.HasIndex(t => new { t.TenantId, t.CreatedAt });
            token.HasQueryFilter(t => t.TenantId == CurrentTenantId);
        });

        builder.Entity<AgentLabel>(label =>
        {
            label.ToTable("AgentLabels");
            label.HasKey(l => l.Id);
            label.Property(l => l.Id).ValueGeneratedNever();
            label.Property(l => l.Kind).HasConversion<string>().HasMaxLength(16);
            label.Property(l => l.Name).HasMaxLength(AgentLabel.NameMaxLength);
            label.Property(l => l.Color).HasMaxLength(16);
            label.HasOne<Tenant>().WithMany().HasForeignKey(l => l.TenantId).OnDelete(DeleteBehavior.Restrict);
            // Exact-name backstop: the case-insensitive rule is checked by the use case (a race can only add a name that differs by case).
            label.HasIndex(l => new { l.TenantId, l.Kind, l.Name }).IsUnique();
            label.HasQueryFilter(l => l.TenantId == CurrentTenantId);
        });

        builder.Entity<AgentLabelAssignment>(assignment =>
        {
            assignment.ToTable("AgentLabelAssignments");
            assignment.HasKey(a => new { a.AgentId, a.LabelId });
            assignment.HasOne<Agent>().WithMany().HasForeignKey(a => a.AgentId).OnDelete(DeleteBehavior.Cascade);
            assignment.HasOne<AgentLabel>().WithMany().HasForeignKey(a => a.LabelId).OnDelete(DeleteBehavior.Cascade);
            assignment.HasOne<Tenant>().WithMany().HasForeignKey(a => a.TenantId).OnDelete(DeleteBehavior.Restrict);
            assignment.HasIndex(a => a.LabelId);
            assignment.HasIndex(a => a.TenantId);
            assignment.HasQueryFilter(a => a.TenantId == CurrentTenantId);
        });

        builder.Entity<Destination>(destination =>
        {
            destination.ToTable("Destinations");
            destination.HasKey(d => d.Id);
            destination.Property(d => d.Id).ValueGeneratedNever();
            destination.Property(d => d.Name).HasMaxLength(Destination.NameMaxLength);
            destination.Property(d => d.Type).HasConversion<string>().HasMaxLength(16);
            destination.Property(d => d.Status).HasConversion<string>().HasMaxLength(16);
            destination.Property(d => d.RootFolder).HasMaxLength(Destination.RootFolderMaxLength);
            destination.Property(d => d.EncryptedRcloneConfig).HasColumnType("text");
            destination.Property(d => d.OAuthNonceHash).HasMaxLength(64);
            destination.HasOne<Tenant>().WithMany().HasForeignKey(d => d.TenantId).OnDelete(DeleteBehavior.Restrict);
            // Exact-name backstop: the case-insensitive rule is checked by the use case.
            destination.HasIndex(d => new { d.TenantId, d.Name }).IsUnique();
            destination.HasQueryFilter(d => d.TenantId == CurrentTenantId);
        });

        builder.Entity<BackupJob>(job =>
        {
            job.ToTable("BackupJobs");
            job.HasKey(j => j.Id);
            job.Property(j => j.Id).ValueGeneratedNever();
            job.Property(j => j.Name).HasMaxLength(JobSettings.NameMaxLength);
            job.Property(j => j.Sources)
                .HasConversion(new JobSourcesConverter(), JobSourcesConverter.Comparer)
                .HasColumnType("jsonb");
            job.Property(j => j.Bandwidth)
                .HasConversion(new BandwidthLimitConverter(), BandwidthLimitConverter.Comparer)
                .HasColumnType("jsonb");
            job.Property(j => j.Cron).HasMaxLength(JobSchedule.CronMaxLength);
            // No database default in the model: EF would skip a false or a first enum value on insert (sentinel). The
            // migration fills the existing rows.
            job.Property(j => j.TimeZone).HasMaxLength(JobSchedule.TimeZoneMaxLength);
            job.Property(j => j.PruneMode).HasConversion<string>().HasMaxLength(16);
            job.Property(j => j.PreHook).HasMaxLength(JobHooks.NameMaxLength);
            job.Property(j => j.PostHook).HasMaxLength(JobHooks.NameMaxLength);
            job.Property(j => j.ConsistencyProject).HasMaxLength(128);
            job.Ignore(j => j.Schedule);
            job.Ignore(j => j.Retention);
            job.Ignore(j => j.Hooks);
            job.Ignore(j => j.DockerConsistency);
            job.Ignore(j => j.RestoreTest);
            // Restrict: a destination used by a job cannot be deleted (the use case says why first).
            job.HasOne<Agent>().WithMany().HasForeignKey(j => j.AgentId).OnDelete(DeleteBehavior.Restrict);
            job.HasOne<Destination>().WithMany().HasForeignKey(j => j.DestinationId).OnDelete(DeleteBehavior.Restrict);
            job.HasOne<Tenant>().WithMany().HasForeignKey(j => j.TenantId).OnDelete(DeleteBehavior.Restrict);
            // Exact-name backstop: the case-insensitive rule is checked by the use case.
            job.HasIndex(j => new { j.TenantId, j.AgentId, j.Name }).IsUnique();
            job.HasIndex(j => j.DestinationId);
            job.HasQueryFilter(j => j.TenantId == CurrentTenantId);
        });

        builder.Entity<Repository>(repository =>
        {
            repository.ToTable("Repositories");
            repository.HasKey(r => r.Id);
            repository.Property(r => r.Id).ValueGeneratedNever();
            repository.Property(r => r.Path).HasMaxLength(Destination.RootFolderMaxLength + 37);
            repository.Property(r => r.EncryptedPassword).HasColumnType("text");
            repository.Ignore(r => r.Integrity);
            repository.HasOne<Agent>().WithMany().HasForeignKey(r => r.AgentId).OnDelete(DeleteBehavior.Restrict);
            repository.HasOne<Destination>().WithMany().HasForeignKey(r => r.DestinationId).OnDelete(DeleteBehavior.Restrict);
            repository.HasOne<Tenant>().WithMany().HasForeignKey(r => r.TenantId).OnDelete(DeleteBehavior.Restrict);
            // One repository per agent and destination: a concurrent creation loses on this index and reuses the winner.
            repository.HasIndex(r => new { r.AgentId, r.DestinationId }).IsUnique();
            repository.HasIndex(r => r.DestinationId);
            repository.HasIndex(r => r.TenantId);
            repository.HasQueryFilter(r => r.TenantId == CurrentTenantId);
        });

        builder.Entity<JobRun>(run =>
        {
            run.ToTable("JobRuns");
            run.HasKey(r => r.Id);
            // The agent's run_id: a second creation of the same run fails on the key (idempotence).
            run.Property(r => r.Id).ValueGeneratedNever();
            run.Property(r => r.Trigger).HasConversion<string>().HasMaxLength(16);
            run.Property(r => r.Status).HasConversion<string>().HasMaxLength(16);
            run.Property(r => r.SnapshotId).HasMaxLength(RunSummary.SnapshotIdMaxLength);
            run.Property(r => r.ErrorMessage).HasMaxLength(JobRun.MessageMaxLength);
            // No key to the job: a deleted job keeps its history. Agents are never deleted (revoked only).
            run.HasOne<Agent>().WithMany().HasForeignKey(r => r.AgentId).OnDelete(DeleteBehavior.Restrict);
            run.HasOne<Tenant>().WithMany().HasForeignKey(r => r.TenantId).OnDelete(DeleteBehavior.Restrict);
            run.HasIndex(r => new { r.TenantId, r.StartedAt });
            run.HasIndex(r => new { r.JobId, r.StartedAt });
            run.HasIndex(r => new { r.AgentId, r.StartedAt });
            // The sweep of lost runs reads the running ones only.
            run.HasIndex(r => new { r.Status, r.LastSeenAt });
            run.HasQueryFilter(r => r.TenantId == CurrentTenantId);
        });

        builder.Entity<RepositoryStats>(stats =>
        {
            stats.ToTable("RepositoryStats");
            stats.HasKey(s => s.Id);
            stats.Property(s => s.Id).ValueGeneratedNever();
            // The measures go with their repository (repositories are not deleted in this phase).
            stats.HasOne<Repository>().WithMany().HasForeignKey(s => s.RepositoryId).OnDelete(DeleteBehavior.Cascade);
            stats.HasOne<Tenant>().WithMany().HasForeignKey(s => s.TenantId).OnDelete(DeleteBehavior.Restrict);
            stats.HasIndex(s => new { s.RepositoryId, s.CollectedAt });
            stats.HasIndex(s => new { s.TenantId, s.CollectedAt });
            stats.HasQueryFilter(s => s.TenantId == CurrentTenantId);
        });

        builder.Entity<DockerDiscovery>(discovery =>
        {
            discovery.ToTable("DockerDiscoveries");
            // One row per agent, replaced by each discovery, gone with the agent.
            discovery.HasKey(d => d.AgentId);
            discovery.Property(d => d.AgentId).ValueGeneratedNever();
            discovery.HasOne<Agent>().WithOne().HasForeignKey<DockerDiscovery>(d => d.AgentId).OnDelete(DeleteBehavior.Cascade);
            discovery.HasOne<Tenant>().WithMany().HasForeignKey(d => d.TenantId).OnDelete(DeleteBehavior.Restrict);
            discovery.Property(d => d.DockerVersion).HasMaxLength(DockerDiscovery.MaxVersionLength);
            discovery.Property(d => d.Containers)
                .HasConversion(new DockerDiscoveryListConverter<DockerDatabaseContainer>(), DockerDiscoveryListConverter<DockerDatabaseContainer>.Comparer)
                .HasColumnType("jsonb");
            discovery.Property(d => d.Projects)
                .HasConversion(new DockerDiscoveryListConverter<DockerComposeProject>(), DockerDiscoveryListConverter<DockerComposeProject>.Comparer)
                .HasColumnType("jsonb");
            discovery.HasIndex(d => d.TenantId);
            discovery.HasQueryFilter(d => d.TenantId == CurrentTenantId);
        });

        builder.Entity<DatabaseInstance>(instance =>
        {
            instance.ToTable("DatabaseInstances");
            instance.HasKey(i => i.Id);
            instance.Property(i => i.Id).ValueGeneratedNever();
            instance.Property(i => i.Name).HasMaxLength(DatabaseInstanceSettings.NameMaxLength);
            instance.Property(i => i.Engine).HasConversion<string>().HasMaxLength(16);
            instance.Property(i => i.Mode).HasConversion<string>().HasMaxLength(16);
            instance.Property(i => i.ContainerId).HasMaxLength(64);
            instance.Property(i => i.ComposeProject).HasMaxLength(128);
            instance.Property(i => i.Host).HasMaxLength(DatabaseNames.MaxHostLength);
            instance.Property(i => i.Username).HasMaxLength(DatabaseNames.MaxUsernameLength);
            instance.Property(i => i.EncryptedPassword).HasColumnType("text");
            instance.Property(i => i.FilePath).HasMaxLength(DatabaseNames.MaxFilePathLength);
            instance.Ignore(i => i.HasStoredPassword);
            // Agents are revoked, not deleted; the cascade only keeps the database consistent if one ever is.
            instance.HasOne<Agent>().WithMany().HasForeignKey(i => i.AgentId).OnDelete(DeleteBehavior.Cascade);
            instance.HasOne<Tenant>().WithMany().HasForeignKey(i => i.TenantId).OnDelete(DeleteBehavior.Restrict);
            // Exact-name backstop: the case-insensitive rule is checked by the use case.
            instance.HasIndex(i => new { i.TenantId, i.AgentId, i.Name }).IsUnique();
            instance.HasIndex(i => i.AgentId);
            instance.HasQueryFilter(i => i.TenantId == CurrentTenantId);
        });

        builder.Entity<DatabaseRestore>(restore =>
        {
            restore.ToTable("DatabaseRestores");
            restore.HasKey(r => r.Id);
            // Chosen by the server and echoed by the agent as the run id.
            restore.Property(r => r.Id).ValueGeneratedNever();
            restore.Property(r => r.Database).HasMaxLength(DatabaseNames.MaxDatabaseNameLength);
            restore.Property(r => r.TargetDatabase).HasMaxLength(DatabaseNames.MaxDatabaseNameLength);
            restore.Property(r => r.Snapshot).HasMaxLength(DatabaseRestore.SnapshotMaxLength);
            restore.Property(r => r.Status).HasConversion<string>().HasMaxLength(16);
            restore.Property(r => r.Message).HasMaxLength(DatabaseRestore.MessageMaxLength);
            // No key to the job nor the instances: the history stays when they are deleted. Agents are never deleted.
            restore.HasOne<Agent>().WithMany().HasForeignKey(r => r.AgentId).OnDelete(DeleteBehavior.Restrict);
            restore.HasOne<Tenant>().WithMany().HasForeignKey(r => r.TenantId).OnDelete(DeleteBehavior.Restrict);
            restore.HasIndex(r => new { r.TenantId, r.RequestedAt });
            restore.HasIndex(r => new { r.SourceInstanceId, r.RequestedAt });
            restore.HasIndex(r => new { r.TargetInstanceId, r.RequestedAt });
            // The sweep of lost restores reads the pending and running ones only.
            restore.HasIndex(r => new { r.Status, r.LastSeenAt });
            restore.HasQueryFilter(r => r.TenantId == CurrentTenantId);
        });

        builder.Entity<FileRestore>(restore =>
        {
            restore.ToTable("FileRestores");
            restore.HasKey(r => r.Id);
            // Chosen by the server and echoed by the agent as the run id.
            restore.Property(r => r.Id).ValueGeneratedNever();
            restore.Property(r => r.SnapshotId).HasMaxLength(FileRestore.SnapshotMaxLength);
            restore.Property(r => r.Paths).HasColumnType("text[]");
            restore.Property(r => r.Status).HasConversion<string>().HasMaxLength(16);
            restore.Property(r => r.RestoreDirectory).HasMaxLength(FileRestore.DirectoryMaxLength);
            restore.Property(r => r.Message).HasMaxLength(FileRestore.MessageMaxLength);
            restore.Ignore(r => r.CrossAgent);
            // No key to the job: the history stays when it is deleted. Agents are never deleted.
            restore.HasOne<Agent>().WithMany().HasForeignKey(r => r.SourceAgentId).OnDelete(DeleteBehavior.Restrict);
            restore.HasOne<Agent>().WithMany().HasForeignKey(r => r.TargetAgentId).OnDelete(DeleteBehavior.Restrict);
            restore.HasOne<Tenant>().WithMany().HasForeignKey(r => r.TenantId).OnDelete(DeleteBehavior.Restrict);
            restore.HasIndex(r => new { r.TenantId, r.RequestedAt });
            restore.HasIndex(r => new { r.JobId, r.RequestedAt });
            restore.HasIndex(r => new { r.SourceAgentId, r.RequestedAt });
            restore.HasIndex(r => new { r.TargetAgentId, r.RequestedAt });
            // The sweep of lost restores reads the pending and running ones only.
            restore.HasIndex(r => new { r.Status, r.LastSeenAt });
            restore.HasQueryFilter(r => r.TenantId == CurrentTenantId);
        });

        builder.Entity<AgentUpdatePackage>(package =>
        {
            package.ToTable("AgentUpdatePackages");
            package.HasKey(p => p.Id);
            package.Property(p => p.Id).ValueGeneratedNever();
            package.Property(p => p.Product).HasMaxLength(AgentUpdatePackage.ProductMaxLength);
            package.Property(p => p.Version).HasMaxLength(AgentUpdate.VersionMaxLength);
            package.Property(p => p.Rid).HasMaxLength(16);
            package.Property(p => p.Sha256).HasMaxLength(64);
            package.Property(p => p.Signature).HasMaxLength(AgentUpdatePackage.SignatureMaxLength);
            package.HasOne<Tenant>().WithMany().HasForeignKey(p => p.TenantId).OnDelete(DeleteBehavior.Restrict);
            package.HasIndex(p => new { p.TenantId, p.Product, p.Version, p.Rid }).IsUnique();
            package.HasQueryFilter(p => p.TenantId == CurrentTenantId);
        });

        builder.Entity<AgentUpdate>(update =>
        {
            update.ToTable("AgentUpdates");
            update.HasKey(u => u.Id);
            // Chosen by the server and echoed by the agent.
            update.Property(u => u.Id).ValueGeneratedNever();
            update.Property(u => u.FromVersion).HasMaxLength(AgentUpdate.VersionMaxLength);
            update.Property(u => u.ToVersion).HasMaxLength(AgentUpdate.VersionMaxLength);
            update.Property(u => u.Status).HasConversion<string>().HasMaxLength(16);
            update.Property(u => u.Reason).HasMaxLength(AgentUpdate.ReasonMaxLength);
            update.Ignore(u => u.IsFinished);
            // No key to the package: the history stays when it is deleted. Agents are never deleted.
            update.HasOne<Agent>().WithMany().HasForeignKey(u => u.AgentId).OnDelete(DeleteBehavior.Restrict);
            update.HasOne<Tenant>().WithMany().HasForeignKey(u => u.TenantId).OnDelete(DeleteBehavior.Restrict);
            update.HasIndex(u => new { u.TenantId, u.RequestedAt });
            update.HasIndex(u => new { u.AgentId, u.RequestedAt });
            update.HasIndex(u => u.PackageId);
            // The sweep reads the updates in progress only.
            update.HasIndex(u => new { u.Status, u.LastSeenAt });
            update.HasQueryFilter(u => u.TenantId == CurrentTenantId);
        });

        builder.Entity<AgentUpdateRollout>(rollout =>
        {
            rollout.ToTable("AgentUpdateRollouts");
            rollout.HasKey(r => r.Id);
            rollout.Property(r => r.Id).ValueGeneratedNever();
            rollout.Property(r => r.Version).HasMaxLength(AgentUpdate.VersionMaxLength);
            rollout.Property(r => r.Status).HasConversion<string>().HasMaxLength(16);
            rollout.Property(r => r.Reason).HasMaxLength(AgentUpdateRollout.ReasonMaxLength);
            rollout.Ignore(r => r.IsFinished);
            // No key to the package or the group: the history stays when they are deleted.
            rollout.HasOne<Tenant>().WithMany().HasForeignKey(r => r.TenantId).OnDelete(DeleteBehavior.Restrict);
            rollout.HasIndex(r => new { r.TenantId, r.RequestedAt });
            // The service reads the rollouts still running only.
            rollout.HasIndex(r => r.Status);
            rollout.HasQueryFilter(r => r.TenantId == CurrentTenantId);
        });

        builder.Entity<AgentUpdateRolloutTarget>(target =>
        {
            target.ToTable("AgentUpdateRolloutTargets");
            target.HasKey(t => new { t.RolloutId, t.AgentId });
            target.Property(t => t.State).HasConversion<string>().HasMaxLength(16);
            target.Property(t => t.SkipReason).HasMaxLength(AgentUpdateRollout.ReasonMaxLength);
            target.HasOne<AgentUpdateRollout>().WithMany().HasForeignKey(t => t.RolloutId).OnDelete(DeleteBehavior.Cascade);
            target.HasOne<Agent>().WithMany().HasForeignKey(t => t.AgentId).OnDelete(DeleteBehavior.Restrict);
            target.HasOne<Tenant>().WithMany().HasForeignKey(t => t.TenantId).OnDelete(DeleteBehavior.Restrict);
            target.HasIndex(t => t.AgentId);
            target.HasQueryFilter(t => t.TenantId == CurrentTenantId);
        });

        builder.Entity<EmailSettings>(email =>
        {
            email.ToTable("EmailSettings");
            // One row per tenant: the tenant is the key.
            email.HasKey(e => e.TenantId);
            email.Property(e => e.TenantId).ValueGeneratedNever();
            email.Property(e => e.Host).HasMaxLength(Domain.Alerts.EmailSettings.HostMaxLength);
            email.Property(e => e.Security).HasConversion<string>().HasMaxLength(16);
            email.Property(e => e.Username).HasMaxLength(Domain.Alerts.EmailSettings.UserMaxLength);
            email.Property(e => e.FromAddress).HasMaxLength(JobAlerts.AddressMaxLength);
            email.Property(e => e.FromName).HasMaxLength(Domain.Alerts.EmailSettings.NameMaxLength);
            email.HasOne<Tenant>().WithMany().HasForeignKey(e => e.TenantId).OnDelete(DeleteBehavior.Restrict);
            email.HasQueryFilter(e => e.TenantId == CurrentTenantId);
        });

        builder.Entity<AlertThresholds>(thresholds =>
        {
            thresholds.ToTable("AlertThresholds");
            thresholds.HasKey(t => t.TenantId);
            thresholds.Property(t => t.TenantId).ValueGeneratedNever();
            thresholds.HasOne<Tenant>().WithMany().HasForeignKey(t => t.TenantId).OnDelete(DeleteBehavior.Restrict);
            thresholds.HasQueryFilter(t => t.TenantId == CurrentTenantId);
        });

        builder.Entity<IntegrityCheck>(check =>
        {
            check.ToTable("IntegrityChecks");
            check.HasKey(c => c.Id);
            // Chosen by the server and echoed by the agent as the run id.
            check.Property(c => c.Id).ValueGeneratedNever();
            check.Property(c => c.Trigger).HasConversion<string>().HasMaxLength(16);
            check.Property(c => c.Status).HasConversion<string>().HasMaxLength(16);
            check.Property(c => c.Message).HasMaxLength(MaintenanceOperation.MessageMaxLength);
            check.Property(c => c.BrokenPacks).HasColumnType("text[]");
            check.Property(c => c.Errors).HasColumnType("text[]");
            // The history stays when the job is deleted; the repository and the agent are never deleted while they have one.
            check.HasOne<Repository>().WithMany().HasForeignKey(c => c.RepositoryId).OnDelete(DeleteBehavior.Cascade);
            check.HasOne<Agent>().WithMany().HasForeignKey(c => c.AgentId).OnDelete(DeleteBehavior.Restrict);
            check.HasOne<Tenant>().WithMany().HasForeignKey(c => c.TenantId).OnDelete(DeleteBehavior.Restrict);
            check.HasIndex(c => new { c.RepositoryId, c.RequestedAt });
            check.HasIndex(c => c.TenantId);
            // The sweep of lost operations reads the pending and running ones only.
            check.HasIndex(c => new { c.Status, c.LastSeenAt });
            check.HasQueryFilter(c => c.TenantId == CurrentTenantId);
        });

        builder.Entity<RestoreTest>(test =>
        {
            test.ToTable("RestoreTests");
            test.HasKey(t => t.Id);
            test.Property(t => t.Id).ValueGeneratedNever();
            test.Property(t => t.Trigger).HasConversion<string>().HasMaxLength(16);
            test.Property(t => t.Status).HasConversion<string>().HasMaxLength(16);
            test.Property(t => t.Message).HasMaxLength(MaintenanceOperation.MessageMaxLength);
            test.Property(t => t.SnapshotId).HasMaxLength(64);
            test.Property(t => t.Files)
                .HasConversion(new RestoreTestFilesConverter(), RestoreTestFilesConverter.Comparer)
                .HasColumnType("jsonb");
            // No key to the job: the history stays when it is deleted. Agents are never deleted.
            test.HasOne<Agent>().WithMany().HasForeignKey(t => t.AgentId).OnDelete(DeleteBehavior.Restrict);
            test.HasOne<Tenant>().WithMany().HasForeignKey(t => t.TenantId).OnDelete(DeleteBehavior.Restrict);
            test.HasIndex(t => new { t.JobId, t.RequestedAt });
            test.HasIndex(t => t.TenantId);
            test.HasIndex(t => new { t.Status, t.LastSeenAt });
            test.HasQueryFilter(t => t.TenantId == CurrentTenantId);
        });

        builder.Entity<DeletionRequest>(deletion =>
        {
            deletion.ToTable("DeletionRequests");
            deletion.HasKey(d => d.Id);
            deletion.Property(d => d.Id).ValueGeneratedNever();
            deletion.Property(d => d.Trigger).HasConversion<string>().HasMaxLength(16);
            deletion.Property(d => d.Status).HasConversion<string>().HasMaxLength(16);
            deletion.Property(d => d.Message).HasMaxLength(MaintenanceOperation.MessageMaxLength);
            deletion.Property(d => d.SnapshotIds).HasColumnType("text[]");
            deletion.HasOne<Agent>().WithMany().HasForeignKey(d => d.AgentId).OnDelete(DeleteBehavior.Restrict);
            deletion.HasOne<Tenant>().WithMany().HasForeignKey(d => d.TenantId).OnDelete(DeleteBehavior.Restrict);
            deletion.HasIndex(d => new { d.JobId, d.RequestedAt });
            deletion.HasIndex(d => d.TenantId);
            // The maintenance pass reads the scheduled ones past their grace period; the sweep the pending and running ones.
            deletion.HasIndex(d => new { d.Status, d.EffectiveAt });
            deletion.HasIndex(d => new { d.Status, d.LastSeenAt });
            deletion.HasQueryFilter(d => d.TenantId == CurrentTenantId);
        });

        builder.Entity<ProtectionSettings>(protection =>
        {
            protection.ToTable("ProtectionSettings");
            protection.HasKey(p => p.TenantId);
            protection.Property(p => p.TenantId).ValueGeneratedNever();
            protection.Ignore(p => p.EffectiveMinimumRetentionDays);
            protection.Ignore(p => p.EffectiveDeletionGraceHours);
            protection.HasOne<Tenant>().WithMany().HasForeignKey(p => p.TenantId).OnDelete(DeleteBehavior.Restrict);
            protection.HasQueryFilter(p => p.TenantId == CurrentTenantId);
        });

        builder.Entity<NotificationChannel>(channel =>
        {
            channel.ToTable("NotificationChannels");
            channel.HasKey(c => c.Id);
            channel.Property(c => c.Id).ValueGeneratedNever();
            channel.Property(c => c.Type).HasConversion<string>().HasMaxLength(16);
            channel.Property(c => c.Name).HasMaxLength(NotificationChannel.NameMaxLength);
            channel.Property(c => c.UrlHost).HasMaxLength(NotificationChannel.UrlMaxLength);
            channel.Property(c => c.Settings)
                .HasConversion(
                    settings => JsonSerializer.Serialize(settings, JsonSerializerOptions.Web),
                    json => JsonSerializer.Deserialize<ChannelSettings>(json, JsonSerializerOptions.Web)!,
                    new ValueComparer<ChannelSettings>(
                        (a, b) => JsonSerializer.Serialize(a, JsonSerializerOptions.Web) == JsonSerializer.Serialize(b, JsonSerializerOptions.Web),
                        settings => JsonSerializer.Serialize(settings, JsonSerializerOptions.Web).GetHashCode(StringComparison.Ordinal),
                        settings => settings))
                .HasColumnType("jsonb");
            channel.HasOne<Tenant>().WithMany().HasForeignKey(c => c.TenantId).OnDelete(DeleteBehavior.Restrict);
            // One default e-mail channel per tenant (F36).
            channel.HasIndex(c => c.TenantId).HasFilter("\"IsDefault\"").IsUnique();
            channel.HasQueryFilter(c => c.TenantId == CurrentTenantId);
        });

        builder.Entity<NotificationRule>(rule =>
        {
            rule.ToTable("NotificationRules");
            rule.HasKey(r => r.Id);
            rule.Property(r => r.Id).ValueGeneratedNever();
            rule.Property(r => r.Name).HasMaxLength(NotificationRule.NameMaxLength);
            rule.Property(r => r.Event).HasConversion<string>().HasMaxLength(32);
            rule.Property(r => r.Filter)
                .HasConversion(
                    filter => JsonSerializer.Serialize(filter, JsonSerializerOptions.Web),
                    json => JsonSerializer.Deserialize<RuleFilter>(json, JsonSerializerOptions.Web)!,
                    new ValueComparer<RuleFilter>(
                        (a, b) => JsonSerializer.Serialize(a, JsonSerializerOptions.Web) == JsonSerializer.Serialize(b, JsonSerializerOptions.Web),
                        filter => JsonSerializer.Serialize(filter, JsonSerializerOptions.Web).GetHashCode(StringComparison.Ordinal),
                        filter => filter))
                .HasColumnType("jsonb");
            // Restrict: a channel used by a rule cannot be deleted (the use case says why first).
            rule.HasOne<NotificationChannel>().WithMany().HasForeignKey(r => r.ChannelId).OnDelete(DeleteBehavior.Restrict);
            // The rules of a job's e-mail alerts go with the job.
            rule.HasOne<BackupJob>().WithMany().HasForeignKey(r => r.OwnerJobId).OnDelete(DeleteBehavior.Cascade);
            rule.HasOne<Tenant>().WithMany().HasForeignKey(r => r.TenantId).OnDelete(DeleteBehavior.Restrict);
            rule.HasIndex(r => new { r.TenantId, r.Event });
            rule.HasIndex(r => new { r.OwnerJobId, r.Event }).IsUnique().HasFilter("\"OwnerJobId\" IS NOT NULL");
            rule.HasQueryFilter(r => r.TenantId == CurrentTenantId);
        });

        builder.Entity<MessageTemplate>(template =>
        {
            template.ToTable("MessageTemplates");
            template.HasKey(t => t.Id);
            template.Property(t => t.Id).ValueGeneratedNever();
            template.Property(t => t.Event).HasConversion<string>().HasMaxLength(32);
            template.Property(t => t.Locale).HasMaxLength(8);
            template.Property(t => t.Kind).HasConversion<string>().HasMaxLength(16);
            template.Property(t => t.Subject).HasMaxLength(MessageTemplate.SubjectMaxLength);
            template.Property(t => t.Html).HasMaxLength(MessageTemplate.HtmlMaxLength);
            template.Property(t => t.Text).HasMaxLength(MessageTemplate.TextMaxLength);
            template.HasOne<Tenant>().WithMany().HasForeignKey(t => t.TenantId).OnDelete(DeleteBehavior.Restrict);
            // At most one custom template per event, language and kind of channel.
            template.HasIndex(t => new { t.TenantId, t.Event, t.Locale, t.Kind }).IsUnique();
            template.HasQueryFilter(t => t.TenantId == CurrentTenantId);
        });

        builder.Entity<JobTemplate>(template =>
        {
            template.ToTable("JobTemplates");
            template.HasKey(t => t.Id);
            template.Property(t => t.Id).ValueGeneratedNever();
            template.Property(t => t.Name).HasMaxLength(JobTemplate.NameMaxLength);
            template.Property(t => t.Description).HasMaxLength(JobTemplate.DescriptionMaxLength);
            template.Property(t => t.Parameters)
                .HasConversion(JobTemplateJson.ParametersConverter(), JobTemplateJson.ParametersComparer())
                .HasColumnType("jsonb");
            template.Property(t => t.Definition)
                .HasConversion(JobTemplateJson.DefinitionConverter(), JobTemplateJson.DefinitionComparer())
                .HasColumnType("jsonb");
            template.HasOne<Tenant>().WithMany().HasForeignKey(t => t.TenantId).OnDelete(DeleteBehavior.Restrict);
            // Exact-name backstop: the case-insensitive rule is checked by the use case.
            template.HasIndex(t => new { t.TenantId, t.Name }).IsUnique();
            template.HasQueryFilter(t => t.TenantId == CurrentTenantId);
        });

        builder.Entity<JobAnomaly>(anomaly =>
        {
            anomaly.ToTable("JobAnomalies");
            anomaly.HasKey(a => a.Id);
            anomaly.Property(a => a.Id).ValueGeneratedNever();
            anomaly.Property(a => a.Metric).HasConversion<string>().HasMaxLength(16);
            // No key to the job nor the run: the history stays when the job is deleted. Agents are never deleted.
            anomaly.HasOne<Agent>().WithMany().HasForeignKey(a => a.AgentId).OnDelete(DeleteBehavior.Restrict);
            anomaly.HasOne<Tenant>().WithMany().HasForeignKey(a => a.TenantId).OnDelete(DeleteBehavior.Restrict);
            // One anomaly per run and figure, whatever the number of times the end of the run is handled.
            anomaly.HasIndex(a => new { a.RunId, a.Metric }).IsUnique();
            anomaly.HasIndex(a => new { a.TenantId, a.DetectedAt });
            anomaly.HasIndex(a => new { a.JobId, a.DetectedAt });
            anomaly.HasQueryFilter(a => a.TenantId == CurrentTenantId);
        });

        builder.Entity<NotificationSettings>(settings =>
        {
            settings.ToTable("NotificationSettings");
            settings.HasKey(s => s.TenantId);
            settings.Property(s => s.TenantId).ValueGeneratedNever();
            settings.Property(s => s.ReportDay).HasConversion<string>().HasMaxLength(16);
            settings.Property(s => s.ReportTimeZone).HasMaxLength(Domain.Notifications.NotificationSettings.TimeZoneMaxLength);
            settings.HasOne<Tenant>().WithMany().HasForeignKey(s => s.TenantId).OnDelete(DeleteBehavior.Restrict);
            settings.HasQueryFilter(s => s.TenantId == CurrentTenantId);
        });

        builder.Entity<NotificationDelivery>(delivery =>
        {
            delivery.ToTable("NotificationDeliveries");
            delivery.HasKey(d => d.Id);
            delivery.Property(d => d.Id).ValueGeneratedNever();
            delivery.Property(d => d.ChannelType).HasConversion<string>().HasMaxLength(16);
            delivery.Property(d => d.ChannelName).HasMaxLength(NotificationChannel.NameMaxLength);
            delivery.Property(d => d.Event).HasConversion<string>().HasMaxLength(32);
            delivery.Property(d => d.Status).HasConversion<string>().HasMaxLength(16);
            delivery.Property(d => d.LastError).HasMaxLength(NotificationDelivery.ErrorMaxLength);
            delivery.Property(d => d.Items)
                .HasConversion(
                    items => JsonSerializer.Serialize(items, JsonSerializerOptions.Web),
                    json => JsonSerializer.Deserialize<List<NotificationModel>>(json, JsonSerializerOptions.Web)!,
                    new ValueComparer<List<NotificationModel>>(
                        (a, b) => a!.SequenceEqual(b!),
                        items => items.Aggregate(0, (hash, item) => HashCode.Combine(hash, item.GetHashCode())),
                        items => items.ToList()))
                .HasColumnType("jsonb");
            // The log outlives the channel and the rule.
            delivery.HasOne<NotificationChannel>().WithMany().HasForeignKey(d => d.ChannelId).OnDelete(DeleteBehavior.SetNull);
            delivery.HasOne<NotificationRule>().WithMany().HasForeignKey(d => d.RuleId).OnDelete(DeleteBehavior.SetNull);
            delivery.HasOne<Tenant>().WithMany().HasForeignKey(d => d.TenantId).OnDelete(DeleteBehavior.Restrict);
            // The dispatcher reads what is pending and due.
            delivery.HasIndex(d => new { d.Status, d.NextAttemptAt });
            delivery.HasIndex(d => new { d.TenantId, d.CreatedAt });
            delivery.HasIndex(d => new { d.RuleId, d.Status });
            delivery.HasQueryFilter(d => d.TenantId == CurrentTenantId);
        });

        builder.Entity<NotificationEmission>(emission =>
        {
            emission.ToTable("NotificationEmissions");
            emission.HasKey(e => e.Id);
            emission.Property(e => e.Id).ValueGeneratedNever();
            emission.Property(e => e.Event).HasConversion<string>().HasMaxLength(32);
            emission.Property(e => e.SubjectKey).HasMaxLength(NotificationEmission.KeyMaxLength);
            emission.Property(e => e.EventKey).HasMaxLength(NotificationEmission.KeyMaxLength);
            emission.HasOne<NotificationRule>().WithMany().HasForeignKey(e => e.RuleId).OnDelete(DeleteBehavior.Cascade);
            emission.HasOne<Tenant>().WithMany().HasForeignKey(e => e.TenantId).OnDelete(DeleteBehavior.Restrict);
            // The same occurrence is notified once by a rule.
            emission.HasIndex(e => new { e.RuleId, e.EventKey }).IsUnique();
            // The minimal delay between two identical notifications.
            emission.HasIndex(e => new { e.RuleId, e.Event, e.SubjectKey, e.CreatedAt });
            emission.HasIndex(e => new { e.TenantId, e.CreatedAt });
            emission.HasQueryFilter(e => e.TenantId == CurrentTenantId);
        });

        builder.Entity<NotificationCondition>(condition =>
        {
            condition.ToTable("NotificationConditions");
            condition.HasKey(c => c.Id);
            condition.Property(c => c.Id).ValueGeneratedNever();
            condition.Property(c => c.Event).HasConversion<string>().HasMaxLength(32);
            condition.Property(c => c.SubjectKey).HasMaxLength(NotificationEmission.KeyMaxLength);
            condition.HasOne<NotificationRule>().WithMany().HasForeignKey(c => c.RuleId).OnDelete(DeleteBehavior.Cascade);
            condition.HasOne<Tenant>().WithMany().HasForeignKey(c => c.TenantId).OnDelete(DeleteBehavior.Restrict);
            condition.HasIndex(c => new { c.RuleId, c.Event, c.SubjectKey }).IsUnique();
            condition.HasIndex(c => new { c.TenantId, c.SubjectKey });
            condition.HasQueryFilter(c => c.TenantId == CurrentTenantId);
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
