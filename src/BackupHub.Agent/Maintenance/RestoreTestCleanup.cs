using Microsoft.Extensions.Hosting;

namespace BackupHub.Agent.Maintenance;

/// <summary>At start, deletes the restore test folders a killed agent left under its data directory (07b, F23).</summary>
public sealed class RestoreTestCleanup(MaintenanceRunner runner) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        runner.PurgeLeftovers();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
