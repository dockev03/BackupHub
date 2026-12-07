using BackupHub.Application.Audit;
using BackupHub.Domain.Audit;
using BackupHub.Server.Configuration;
using Microsoft.Extensions.Options;

namespace BackupHub.Server.Audit;

/// <summary>Records each start in plain HTTP mode (S18). Runs after the startup migrations.</summary>
internal sealed class InsecureHttpAuditor(IOptions<UiOptions> ui, IServiceScopeFactory scopeFactory) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!ui.Value.AllowInsecureHttp)
        {
            return;
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IAuditLog>()
            .WriteAsync(new AuditEvent(AuditAction.InsecureHttpStartup, true), cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
