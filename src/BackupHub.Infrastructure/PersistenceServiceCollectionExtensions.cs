using BackupHub.Application.Audit;
using BackupHub.Application.Tenants;
using BackupHub.Infrastructure.Audit;
using BackupHub.Infrastructure.Identity;
using BackupHub.Infrastructure.Persistence;
using BackupHub.Infrastructure.Tenants;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BackupHub.Infrastructure;

public static class PersistenceServiceCollectionExtensions
{
    /// <summary>Registers the PostgreSQL context (scoped, and as a factory), the startup migrator and the audit log.</summary>
    public static IServiceCollection AddBackupHubPersistence(this IServiceCollection services, string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        // The factory also registers the context as a scoped service.
        services.AddDbContextFactory<BackupHubDbContext>(options => options
                .UseNpgsql(connectionString)
                .AddInterceptors(new TenantSaveChangesInterceptor())
                // Identity's link entities (user roles, claims...) have no TenantId: they are reached through a user.
                .ConfigureWarnings(warnings => warnings.Ignore(CoreEventId.PossibleIncorrectRequiredNavigationWithQueryFilterInteractionWarning)),
            ServiceLifetime.Scoped);
        services.AddScoped<TenantContext>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<TenantContext>());
        services.AddScoped<ITenantScope>(sp => sp.GetRequiredService<TenantContext>());
        services.AddScoped<IPlatformUserDirectory, PlatformUserDirectory>();
        services.AddScoped<ITenantDataProtector, TenantDataProtector>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddHostedService<DatabaseMigrator>();
        services.AddScoped<IAuditLog, EfAuditLog>();
        services.AddScoped<IAuditQuery, EfAuditQuery>();
        return services;
    }

    /// <summary>ASP.NET Core Identity on the PostgreSQL context, recovery codes stored hashed (S1).</summary>
    public static IdentityBuilder AddBackupHubIdentity(this IServiceCollection services, Action<IdentityOptions> configure)
    {
        return services
            .AddIdentity<ApplicationUser, IdentityRole<Guid>>(options =>
            {
                options.Stores.SchemaVersion = BackupHubDbContext.IdentitySchemaVersion;
                configure(options);
            })
            .AddEntityFrameworkStores<BackupHubDbContext>()
            .AddUserStore<HashedRecoveryCodesUserStore>()
            .AddClaimsPrincipalFactory<TenantClaimsPrincipalFactory>()
            .AddSignInManager<BackupHubSignInManager>()
            .AddDefaultTokenProviders();
    }
}
