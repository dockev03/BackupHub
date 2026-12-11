using BackupHub.Application.Alerts;
using BackupHub.Infrastructure.Alerts;
using Microsoft.Extensions.DependencyInjection;

namespace BackupHub.Infrastructure;

public static class AlertsServiceCollectionExtensions
{
    /// <summary>E-mail alerts (F36): SMTP settings, queue, dispatcher, late-job check, templates and thresholds.</summary>
    public static IServiceCollection AddBackupHubAlerts(this IServiceCollection services)
    {
        services.AddOptions<AlertsOptions>().BindConfiguration(AlertsOptions.SectionName).ValidateDataAnnotations().ValidateOnStart();
        services.AddScoped<IEmailAdmin, EfEmailAdmin>();
        services.AddScoped<IRunAlerts, EfRunAlerts>();
        services.AddScoped<IMailOutbox, EfMailOutbox>();
        services.AddScoped<IAlertThresholds, EfAlertThresholds>();
        services.AddSingleton<IMailTransport, MailKitTransport>();
        services.AddSingleton<IMailRenderer, FluidMailRenderer>();
        services.AddSingleton<MailDispatcher>();
        services.AddHostedService(sp => sp.GetRequiredService<MailDispatcher>());
        services.AddSingleton<LateJobSweeper>();
        services.AddHostedService(sp => sp.GetRequiredService<LateJobSweeper>());
        return services;
    }
}
