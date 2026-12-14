using BackupHub.Application.Dashboard;
using BackupHub.Application.Databases;
using BackupHub.Application.Jobs;
using BackupHub.Application.Maintenance;
using BackupHub.Application.Restores;
using BackupHub.Domain.Jobs;
using BackupHub.Infrastructure.Databases;
using BackupHub.Infrastructure.Jobs;
using BackupHub.Infrastructure.Maintenance;
using BackupHub.Infrastructure.Restores;
using Microsoft.Extensions.DependencyInjection;

namespace BackupHub.Infrastructure;

public static class JobsServiceCollectionExtensions
{
    /// <summary>Backup jobs, their repositories, the database instances they use and the secrets handed to the agent at run time.</summary>
    public static IServiceCollection AddBackupHubJobs(this IServiceCollection services)
    {
        services.AddScoped<IBackupJobs, EfBackupJobs>();
        services.AddScoped<IJobTemplates, EfJobTemplates>();
        services.AddScoped<IDatabaseInstances, EfDatabaseInstances>();
        services.AddScoped<IDatabaseRestores, EfDatabaseRestores>();
        services.AddScoped<IFileRestores, EfFileRestores>();
        services.AddScoped<IRepositories, EfRepositories>();
        services.AddScoped<IJobSecrets, EfJobSecrets>();
        services.AddScoped<IJobRuns, EfJobRuns>();
        services.AddSingleton<RunLiveEventHub>();
        services.AddSingleton<IRunLiveEvents>(sp => sp.GetRequiredService<RunLiveEventHub>());
        services.AddSingleton<ICronSchedule, CronosSchedule>();
        services.AddSingleton<IScheduleSync, ScheduleSync>();
        services.AddSingleton<LostRunSweeper>();
        services.AddHostedService(sp => sp.GetRequiredService<LostRunSweeper>());
        services.AddScoped<IDashboard, EfDashboard>();
        services.AddScoped<EfStorageStats>();
        services.AddScoped<IStorageStats>(sp => sp.GetRequiredService<EfStorageStats>());
        services.AddSingleton<RepositoryStatsCollector>();
        services.AddSingleton<IRepositoryStatsRequests>(sp => sp.GetRequiredService<RepositoryStatsCollector>());
        services.AddHostedService(sp => sp.GetRequiredService<RepositoryStatsCollector>());
        services.AddScoped<IMaintenance, EfMaintenance>();
        services.AddSingleton<MaintenanceScheduler>();
        services.AddHostedService(sp => sp.GetRequiredService<MaintenanceScheduler>());
        return services;
    }
}
