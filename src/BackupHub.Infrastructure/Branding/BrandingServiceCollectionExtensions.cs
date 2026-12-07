using BackupHub.Application.Branding;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BackupHub.Infrastructure.Branding;

public static class BrandingServiceCollectionExtensions
{
    /// <summary>Registers <see cref="IBrandProvider"/> (cached, singleton) and <see cref="IBrandAdmin"/>. Needs the persistence services.</summary>
    public static IServiceCollection AddBackupHubBranding(this IServiceCollection services)
    {
        services.AddOptions<BrandingOptions>().BindConfiguration(BrandingOptions.SectionName).ValidateDataAnnotations().ValidateOnStart();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<BrandFileSources>();
        services.AddSingleton<BrandProvider>();
        services.AddSingleton<IBrandProvider>(sp => sp.GetRequiredService<BrandProvider>());
        services.AddScoped<IBrandAdmin, EfBrandAdmin>();
        return services;
    }
}
