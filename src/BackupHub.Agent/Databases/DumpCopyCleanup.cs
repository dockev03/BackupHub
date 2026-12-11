using Microsoft.Extensions.Hosting;

namespace BackupHub.Agent.Databases;

/// <summary>
/// At start, deletes the SQLite copies a killed run left behind (<see cref="DatabaseDumper.PurgeCopies"/>): a copy holds
/// a whole database and must not outlive its run (docs/DATABASES.md).
/// </summary>
public sealed class DumpCopyCleanup(DatabaseDumper dumper) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        dumper.PurgeCopies();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
