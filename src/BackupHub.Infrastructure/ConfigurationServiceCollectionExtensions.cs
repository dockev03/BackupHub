using BackupHub.Application.Configuration;
using BackupHub.Infrastructure.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BackupHub.Infrastructure;

public static class ConfigurationServiceCollectionExtensions
{
    /// <summary>
    /// The encrypted export and import of the configuration (F45). Needs the persistence, branding, jobs and alerts
    /// services: an import validates each entry with their rules.
    /// </summary>
    public static IServiceCollection AddBackupHubConfigurationTransfer(this IServiceCollection services)
    {
        services.TryAddSingleton(KdfParameters.Default);
        services.AddScoped<ConfigurationReader>();
        services.AddScoped<ConfigurationApplier>();
        services.AddScoped<IConfigurationTransfer, EfConfigurationTransfer>();
        return services;
    }
}
