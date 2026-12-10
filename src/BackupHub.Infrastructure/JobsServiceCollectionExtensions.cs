using BackupHub.Application.Jobs;
using BackupHub.Infrastructure.Jobs;
using Microsoft.Extensions.DependencyInjection;

namespace BackupHub.Infrastructure;

public static class JobsServiceCollectionExtensions
{
    /// <summary>Backup jobs, their repositories and the secrets handed to the agent at run time.</summary>
    public static IServiceCollection AddBackupHubJobs(this IServiceCollection services)
    {
        services.AddScoped<IBackupJobs, EfBackupJobs>();
        services.AddScoped<IRepositories, EfRepositories>();
        services.AddScoped<IJobSecrets, EfJobSecrets>();
        services.AddScoped<IJobRuns, EfJobRuns>();
        services.AddSingleton<RunLiveEventHub>();
        services.AddSingleton<IRunLiveEvents>(sp => sp.GetRequiredService<RunLiveEventHub>());
        services.AddSingleton<LostRunSweeper>();
        services.AddHostedService(sp => sp.GetRequiredService<LostRunSweeper>());
        return services;
    }
}
