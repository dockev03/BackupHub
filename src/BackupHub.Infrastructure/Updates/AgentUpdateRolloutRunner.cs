using BackupHub.Application.Tenants;
using BackupHub.Application.Updates;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BackupHub.Infrastructure.Updates;

/// <summary>
/// Sends the waves of the agent update rollouts (10b-3): every <see cref="UpdatesOptions.RolloutInterval"/>, and at
/// once when a rollout is created, each tenant is looked at in its own scope (S19: no query bypasses the tenant
/// filter). A single loop: two passes never overlap.
/// </summary>
internal sealed partial class AgentUpdateRolloutRunner(
    IServiceScopeFactory scopeFactory,
    IOptions<UpdatesOptions> options,
    ILogger<AgentUpdateRolloutRunner> logger) : BackgroundService, IAgentUpdateRolloutSignal
{
    private readonly SemaphoreSlim _wake = new(0, 1);

    public void Wake()
    {
        try
        {
            _wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // Already woken: the next pass will see the new rollout.
        }
    }

    /// <summary>One pass over every tenant; returns the number of rollouts looked at.</summary>
    internal async Task<int> PassAsync(CancellationToken cancellationToken)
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
            total += await scope.ServiceProvider.GetRequiredService<IAgentUpdateRollouts>().AdvanceAsync(cancellationToken);
        }

        return total;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PassAsync(stoppingToken);
                await _wake.WaitAsync(options.Value.RolloutInterval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                // The database may be down for a while: the next pass tries again.
                LogFailed(logger, exception.GetType().Name);
                try
                {
                    await Task.Delay(options.Value.RolloutInterval, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    public override void Dispose()
    {
        _wake.Dispose();
        base.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The pass over the agent update rollouts failed ({ExceptionType}); next try soon")]
    private static partial void LogFailed(ILogger logger, string exceptionType);
}
