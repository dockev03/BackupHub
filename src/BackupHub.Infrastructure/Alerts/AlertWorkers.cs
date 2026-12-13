using BackupHub.Application.Alerts;
using BackupHub.Application.Notifications;
using BackupHub.Application.Tenants;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BackupHub.Infrastructure.Alerts;

/// <summary>Runs a task in the scope of each tenant in turn (S19: no query bypasses the tenant filter).</summary>
internal static class TenantRounds
{
    public static async Task<int> RunAsync(IServiceScopeFactory scopeFactory, Func<IServiceProvider, Task<int>> work, CancellationToken cancellationToken)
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
            total += await work(scope.ServiceProvider);
        }

        return total;
    }
}

/// <summary>Sends the queued notifications at the interval of <see cref="AlertsOptions.DispatchInterval"/>.</summary>
internal sealed partial class NotificationDispatcher(
    IServiceScopeFactory scopeFactory,
    IOptions<AlertsOptions> options,
    TimeProvider timeProvider,
    ILogger<NotificationDispatcher> logger) : BackgroundService
{
    /// <summary>One pass over every tenant; returns the number of messages sent.</summary>
    internal Task<int> DispatchAsync(DateTimeOffset now, CancellationToken cancellationToken) =>
        TenantRounds.RunAsync(scopeFactory, services => services.GetRequiredService<INotificationOutbox>().DispatchAsync(now, cancellationToken), cancellationToken);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.Value.DispatchInterval, timeProvider);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await DispatchAsync(timeProvider.GetUtcNow(), stoppingToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // The database may be down for a while: the next tick tries again.
                LogFailed(logger, exception.GetType().Name);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The notification queue could not be read ({ExceptionType}); trying again at the next pass")]
    private static partial void LogFailed(ILogger logger, string exceptionType);
}

/// <summary>
/// Looks for the scheduled jobs without success for too long, from the server's own records: an agent switched off
/// cannot report it. Each late job is notified once per lateness (F36).
/// </summary>
internal sealed partial class LateJobSweeper(
    IServiceScopeFactory scopeFactory,
    IOptions<AlertsOptions> options,
    TimeProvider timeProvider,
    ILogger<LateJobSweeper> logger) : BackgroundService
{
    /// <summary>One pass over every tenant; returns the number of late alerts queued.</summary>
    internal Task<int> SweepAsync(DateTimeOffset now, CancellationToken cancellationToken) =>
        TenantRounds.RunAsync(scopeFactory, services => services.GetRequiredService<IRunAlerts>().SweepLateJobsAsync(now, cancellationToken), cancellationToken);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.Value.LateCheckInterval, timeProvider);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await SweepAsync(timeProvider.GetUtcNow(), stoppingToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                LogFailed(logger, exception.GetType().Name);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The late jobs could not be checked ({ExceptionType}); trying again at the next pass")]
    private static partial void LogFailed(ILogger logger, string exceptionType);
}
