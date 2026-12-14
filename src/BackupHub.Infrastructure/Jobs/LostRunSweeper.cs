using BackupHub.Application.Databases;
using BackupHub.Application.Jobs;
using BackupHub.Application.Tenants;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BackupHub.Infrastructure.Jobs;

/// <summary>
/// Marks lost, every minute, the running runs (and the pending or running database restores, 06b) without news for
/// <see cref="RunsOptions.LostAfter"/>, and fails the agent updates without news for
/// <see cref="Updates.UpdatesOptions.StaleAfter"/> (10b-2). Tenant by tenant,
/// each in its own scope (S19): no query bypasses the tenant filter.
/// </summary>
internal sealed partial class LostRunSweeper(
    IServiceScopeFactory scopeFactory,
    IOptions<RunsOptions> options,
    IOptions<Updates.UpdatesOptions> updates,
    TimeProvider timeProvider,
    ILogger<LostRunSweeper> logger) : BackgroundService
{
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    /// <summary>One pass over every tenant; returns the number of runs marked lost.</summary>
    internal async Task<int> SweepAsync(CancellationToken cancellationToken)
    {
        List<Guid> tenants;
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            // Tenants carry no tenant filter: the list of tenants is platform data.
            tenants = await scope.ServiceProvider.GetRequiredService<BackupHubDbContext>().Tenants.AsNoTracking()
                .Select(t => t.Id).ToListAsync(cancellationToken);
        }

        var silentSince = timeProvider.GetUtcNow() - options.Value.LostAfter;
        var updatesSilentSince = timeProvider.GetUtcNow() - updates.Value.StaleAfter;
        var total = 0;
        foreach (var tenantId in tenants)
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<ITenantScope>().Enter(tenantId);
            var lost = await scope.ServiceProvider.GetRequiredService<IJobRuns>().MarkLostAsync(silentSince, cancellationToken);
            // Database restores share the agent's run slot and its heartbeat (06b).
            lost += await scope.ServiceProvider.GetRequiredService<IDatabaseRestores>().MarkLostAsync(silentSince, cancellationToken);
            // File restores too (07a-2).
            lost += await scope.ServiceProvider.GetRequiredService<Application.Restores.IFileRestores>().MarkLostAsync(silentSince, cancellationToken);
            // And the maintenance operations (07b).
            lost += await scope.ServiceProvider.GetRequiredService<Application.Maintenance.IMaintenance>().MarkLostAsync(silentSince, cancellationToken);
            if (lost > 0)
            {
                LogLost(logger, lost, tenantId);
            }

            // Agent updates are not runs: counted apart (10b-2).
            var expired = await scope.ServiceProvider.GetRequiredService<Application.Updates.IAgentUpdates>().ExpireAsync(updatesSilentSince, cancellationToken);
            if (expired > 0)
            {
                LogExpired(logger, expired, tenantId);
            }

            total += lost;
        }

        return total;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, timeProvider);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await SweepAsync(stoppingToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // The database may be down for a while: the next tick tries again.
                LogFailed(logger, exception.GetType().Name);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Count} running runs of tenant {TenantId} had no news for too long: marked lost")]
    private static partial void LogLost(ILogger logger, int count, Guid tenantId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Count} agent updates of tenant {TenantId} had no news for too long: failed")]
    private static partial void LogExpired(ILogger logger, int count, Guid tenantId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The sweep of lost runs failed ({ExceptionType}); next try in a minute")]
    private static partial void LogFailed(ILogger logger, string exceptionType);
}
