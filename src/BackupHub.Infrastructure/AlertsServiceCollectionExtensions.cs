using BackupHub.Application.Alerts;
using BackupHub.Application.Notifications;
using BackupHub.Infrastructure.Alerts;
using BackupHub.Infrastructure.Notifications;
using Microsoft.Extensions.DependencyInjection;

namespace BackupHub.Infrastructure;

public static class AlertsServiceCollectionExtensions
{
    /// <summary>
    /// Notifications (F36, phase 08): SMTP settings, channels and rules, the engine, the send queue and its dispatcher,
    /// the late-job check and the sweep of the conditions, the templates and the thresholds.
    /// </summary>
    public static IServiceCollection AddBackupHubAlerts(this IServiceCollection services)
    {
        services.AddOptions<AlertsOptions>().BindConfiguration(AlertsOptions.SectionName).ValidateDataAnnotations().ValidateOnStart();
        services.AddOptions<NotificationsOptions>().BindConfiguration(NotificationsOptions.SectionName).ValidateDataAnnotations().ValidateOnStart();
        services.AddScoped<IEmailAdmin, EfEmailAdmin>();
        services.AddScoped<IRunAlerts, EfRunAlerts>();
        services.AddScoped<IAlertThresholds, EfAlertThresholds>();
        services.AddScoped<NotificationEngine>();
        services.AddScoped<INotificationEvents>(sp => sp.GetRequiredService<NotificationEngine>());
        services.AddScoped<ChannelSender>();
        services.AddScoped<INotificationOutbox, NotificationOutbox>();
        services.AddScoped<INotificationAdmin, EfNotificationAdmin>();
        services.AddScoped<IMessageTemplateAdmin, EfMessageTemplateAdmin>();
        services.AddScoped<ConditionSweep>();
        services.AddScoped<WeeklyReports>();
        services.AddScoped<INotificationSettingsAdmin, EfNotificationSettingsAdmin>();
        services.AddSingleton<IMailTransport, MailKitTransport>();
        // Scoped: it reads the custom templates of the tenant in scope.
        services.AddScoped<NotificationRenderer>();
        services.AddScoped<IMailRenderer>(sp => sp.GetRequiredService<NotificationRenderer>());
        services.AddSingleton<NotificationHttp>();
        services.AddSingleton<NotificationDispatcher>();
        services.AddHostedService(sp => sp.GetRequiredService<NotificationDispatcher>());
        services.AddSingleton<LateJobSweeper>();
        services.AddHostedService(sp => sp.GetRequiredService<LateJobSweeper>());
        services.AddSingleton<NotificationSweeper>();
        services.AddHostedService(sp => sp.GetRequiredService<NotificationSweeper>());
        return services;
    }
}
