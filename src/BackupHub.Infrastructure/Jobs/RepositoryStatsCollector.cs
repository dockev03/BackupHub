using System.Threading.Channels;
using BackupHub.Application.Jobs;
using BackupHub.Application.Tenants;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BackupHub.Infrastructure.Jobs;

/// <summary>
/// Measures the repositories (F13): every hour, tenant by tenant (S19), those whose last measure is older than
/// <see cref="StorageOptions.StatsInterval"/> and whose agent is connected (a new repository at the next pass); and, out
/// of turn, a job's repository after a run that pruned it, or on a user's request. Measures run one at a time (each takes an agent's command
/// slot and calls Google); a job already waiting is not queued twice.
/// </summary>
internal sealed partial class RepositoryStatsCollector(
    IServiceScopeFactory scopeFactory,
    TimeProvider timeProvider,
    ILogger<RepositoryStatsCollector> logger) : BackgroundService, IRepositoryStatsRequests
{
    internal static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    /// <summary>Requests waiting beyond this are dropped: the hourly pass catches up.</summary>
    internal const int MaxPending = 256;

    private readonly Channel<(Guid TenantId, Guid JobId)> _requests = Channel.CreateBounded<(Guid, Guid)>(
        new BoundedChannelOptions(MaxPending) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });

    private readonly Lock _gate = new();
    private readonly HashSet<Guid> _pending = [];

    public void Request(Guid tenantId, Guid jobId)
    {
        lock (_gate)
        {
            if (!_pending.Add(jobId))
            {
                return;
            }
        }

        if (!_requests.Writer.TryWrite((tenantId, jobId)))
        {
            lock (_gate)
            {
                _pending.Remove(jobId);
            }
        }
    }

    /// <summary>One pass over every tenant: queues the due measures and purges the old ones.</summary>
    internal async Task<int> QueueDueAsync(CancellationToken cancellationToken)
    {
        List<Guid> tenants;
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            // Tenants carry no tenant filter: the list of tenants is platform data.
            tenants = await scope.ServiceProvider.GetRequiredService<BackupHubDbContext>().Tenants.AsNoTracking()
                .Select(t => t.Id).ToListAsync(cancellationToken);
        }

        var queued = 0;
        foreach (var tenantId in tenants)
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<ITenantScope>().Enter(tenantId);
            var stats = scope.ServiceProvider.GetRequiredService<EfStorageStats>();
            await stats.PurgeAsync(cancellationToken);
            foreach (var jobId in await stats.DueAsync(cancellationToken))
            {
                Request(tenantId, jobId);
                queued++;
            }
        }

        return queued;
    }

    /// <summary>Takes the next request and measures it; for the tests.</summary>
    internal async Task<MeasureOutcome> MeasureNextAsync(CancellationToken cancellationToken)
    {
        var (tenantId, jobId) = await _requests.Reader.ReadAsync(cancellationToken);
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<ITenantScope>().Enter(tenantId);
            var outcome = await scope.ServiceProvider.GetRequiredService<EfStorageStats>().MeasureAsync(jobId, cancellationToken);
            LogMeasured(logger, jobId, outcome);
            return outcome;
        }
        finally
        {
            lock (_gate)
            {
                _pending.Remove(jobId);
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var measuring = MeasureLoopAsync(stoppingToken);
        using var timer = new PeriodicTimer(Interval, timeProvider);
        do
        {
            try
            {
                await QueueDueAsync(stoppingToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // The database may be down for a while: the next tick tries again.
                LogFailed(logger, exception.GetType().Name);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));

        await measuring;
    }

    private async Task MeasureLoopAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await MeasureNextAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                LogFailed(logger, exception.GetType().Name);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Repository of job {JobId} measured: {Outcome}")]
    private static partial void LogMeasured(ILogger logger, Guid jobId, MeasureOutcome outcome);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The measure of the repositories failed ({ExceptionType}); next try later")]
    private static partial void LogFailed(ILogger logger, string exceptionType);
}
