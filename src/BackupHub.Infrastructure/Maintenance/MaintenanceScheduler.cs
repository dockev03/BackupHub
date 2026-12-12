using BackupHub.Application.Maintenance;
using BackupHub.Application.Tenants;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BackupHub.Infrastructure.Maintenance;

/// <summary>
/// The maintenance pass (07b, F20, F23, F26): every <see cref="MaintenanceOptions.PassInterval"/>, tenant by tenant,
/// each in its own scope (S19), sends the deletions past their grace period and starts the due integrity checks and
/// restore tests. An agent offline or busy is tried again at a later pass.
/// </summary>
internal sealed partial class MaintenanceScheduler(
    IServiceScopeFactory scopeFactory,
    IOptions<MaintenanceOptions> options,
    TimeProvider timeProvider,
    ILogger<MaintenanceScheduler> logger) : BackgroundService
{
    /// <summary>One pass over every tenant; returns the number of operations an agent took.</summary>
    internal async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        List<Guid> tenants;
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            // Tenants carry no tenant filter: the list of tenants is platform data.
            tenants = await scope.ServiceProvider.GetRequiredService<BackupHubDbContext>().Tenants.AsNoTracking()
                .Select(t => t.Id).ToListAsync(cancellationToken);
        }

        var total = 0;
        foreach (var tenantId in tenants)
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<ITenantScope>().Enter(tenantId);
            var sent = await scope.ServiceProvider.GetRequiredService<IMaintenance>().RunDueAsync(cancellationToken);
            if (sent > 0)
            {
                LogSent(logger, sent, tenantId);
            }

            total += sent;
        }

        return total;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.Value.PassInterval, timeProvider);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await RunAsync(stoppingToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // The database may be down for a while: the next tick tries again.
                LogFailed(logger, exception.GetType().Name);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Maintenance pass: {Count} operations of tenant {TenantId} taken by their agents")]
    private static partial void LogSent(ILogger logger, int count, Guid tenantId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The maintenance pass failed ({ExceptionType}); next try at the next pass")]
    private static partial void LogFailed(ILogger logger, string exceptionType);
}
