using BackupHub.Application.Agents;
using BackupHub.Application.Databases;
using BackupHub.Application.Jobs;
using BackupHub.Application.Tenants;
using BackupHub.Domain.Jobs;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BackupHub.Infrastructure.Jobs;

/// <summary>
/// <see cref="IScheduleSync"/>: one background task per agent with something to send, so a slow agent delays no other.
/// A request made while the agent's task is sending is merged into one more pass, which reads the jobs again: the
/// agent always ends with the latest set, sent in order. The jobs are read in the agent's tenant (S19).
/// </summary>
internal sealed partial class ScheduleSync(
    IServiceScopeFactory scopeFactory,
    IAgentCommands commands,
    ICronSchedule cron,
    TimeProvider timeProvider,
    IHostApplicationLifetime lifetime,
    ILogger<ScheduleSync> logger) : IScheduleSync
{
    private readonly Dictionary<Guid, Pass> _passes = [];
    private readonly Lock _lock = new();

    public void Request(Guid tenantId, Guid agentId, string? knownRevision = null)
    {
        lock (_lock)
        {
            if (_passes.TryGetValue(agentId, out var waiting))
            {
                // Merged into one more pass. The latest request says best what the agent has (a job change: unknown; a
                // new connection: its revision), and the pass compares it with the jobs read again.
                waiting.Again = true;
                waiting.KnownRevision = knownRevision;
                return;
            }

            _passes[agentId] = new Pass(tenantId, knownRevision);
        }

        _ = Task.Run(() => RunAsync(agentId), CancellationToken.None);
    }

    private async Task RunAsync(Guid agentId)
    {
        var stopping = lifetime.ApplicationStopping;
        while (true)
        {
            Guid tenantId;
            string? known;
            lock (_lock)
            {
                var pass = _passes[agentId];
                pass.Again = false;
                tenantId = pass.TenantId;
                known = pass.KnownRevision;
            }

            try
            {
                await SendAsync(tenantId, agentId, known, stopping);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                lock (_lock)
                {
                    _passes.Remove(agentId);
                }

                return;
            }
#pragma warning disable CA1031 // A failed pass is retried at the agent's next connection; it must not end the process.
            catch (Exception e)
#pragma warning restore CA1031
            {
                LogFailed(logger, agentId, e);
            }

            lock (_lock)
            {
                if (!_passes[agentId].Again)
                {
                    _passes.Remove(agentId);
                    return;
                }
            }
        }
    }

    private async Task SendAsync(Guid tenantId, Guid agentId, string? knownRevision, CancellationToken cancellationToken)
    {
        SyncScheduleRequest request;
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<ITenantScope>().Enter(tenantId);
            var db = scope.ServiceProvider.GetRequiredService<BackupHubDbContext>();
            var jobs = await db.BackupJobs.AsNoTracking().Where(j => j.AgentId == agentId).OrderBy(j => j.Id).ToListAsync(cancellationToken);
            var instances = await db.DatabaseInstances.AsNoTracking().Where(i => i.AgentId == agentId).OrderBy(i => i.Id).ToListAsync(cancellationToken);
            var protection = await db.ProtectionSettings.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
            var minimumDays = protection?.EffectiveMinimumRetentionDays ?? Domain.Maintenance.ProtectionSettings.DefaultMinimumRetentionDays;
            var revision = JobMapping.ScheduleRevision(jobs.Select(j => (j.Id, j.Revision)), instances.Select(i => (i.Id, i.Revision)), minimumDays);
            if (string.Equals(revision, knownRevision, StringComparison.Ordinal))
            {
                LogUpToDate(logger, agentId, revision);
                return;
            }

            var now = timeProvider.GetUtcNow();
            request = new SyncScheduleRequest(
                revision,
                // The agent never sees the alerts: the server alone notifies.
                [.. jobs.Select(j => JobMapping.ToDto(j, Notifications.JobAlertRules.Dto(null, j.AlertLateAfterHours), cron, now))],
                [.. instances.Select(DatabaseInstanceDto.From)])
            {
                MinimumRetentionDays = minimumDays,
            };
        }

        var result = await commands.SyncScheduleAsync(tenantId, agentId, request, cancellationToken);
        if (result.Failure is AgentCommandFailure.Offline or AgentCommandFailure.Disconnected)
        {
            // Sent at its next connection, which announces its revision: an agent leaving while its schedule was on
            // the way is no error (05a-2).
            LogOffline(logger, agentId);
        }
        else if (result.Reply is { Status: AgentReplyStatus.Ok, Acknowledged: true })
        {
            LogSent(logger, agentId, request.Revision, request.Jobs.Count);
        }
        else
        {
            LogRefused(logger, agentId, request.Revision, result.Failure, result.Reply?.Status);
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Schedule of agent {AgentId} already at revision {Revision}")]
    private static partial void LogUpToDate(ILogger logger, Guid agentId, string revision);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Agent {AgentId} offline: schedule sent at its next connection")]
    private static partial void LogOffline(ILogger logger, Guid agentId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Schedule revision {Revision} ({Jobs} jobs) acknowledged by agent {AgentId}")]
    private static partial void LogSent(ILogger logger, Guid agentId, string revision, int jobs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Schedule revision {Revision} not acknowledged by agent {AgentId}: {Failure} {Status}")]
    private static partial void LogRefused(ILogger logger, Guid agentId, string revision, AgentCommandFailure failure, AgentReplyStatus? status);

    [LoggerMessage(Level = LogLevel.Error, Message = "Schedule of agent {AgentId} could not be sent")]
    private static partial void LogFailed(ILogger logger, Guid agentId, Exception exception);

    private sealed class Pass(Guid tenantId, string? knownRevision)
    {
        public Guid TenantId { get; } = tenantId;

        public string? KnownRevision { get; set; } = knownRevision;

        public bool Again { get; set; }
    }
}
