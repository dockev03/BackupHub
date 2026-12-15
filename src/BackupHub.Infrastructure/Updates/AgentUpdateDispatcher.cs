using BackupHub.Application.Agents;
using BackupHub.Application.Audit;
using BackupHub.Application.Tenants;
using BackupHub.Application.Updates;
using BackupHub.Domain.Audit;

namespace BackupHub.Infrastructure.Updates;

/// <summary>
/// Records the update of one agent and sends <c>UpdateAgent</c> (10b-2), then audits the request, accepted or not, never
/// with a code (S7, S11). Shared by <c>POST /api/v1/agents/{id}/update</c> and the rollouts (10b-3).
/// </summary>
internal sealed class AgentUpdateDispatcher(
    IAgentUpdates updates,
    IAgentCommands commands,
    ITenantContext tenant,
    IAuditLog audit) : IAgentUpdateDispatcher
{
    public async Task<UpdateDispatch> DispatchAsync(Guid agentId, Guid packageId, Guid userId, Guid? rolloutId, CancellationToken cancellationToken)
    {
        var prepared = await updates.PrepareAsync(agentId, packageId, userId, cancellationToken);
        if (prepared.Outcome != AgentUpdateOutcome.Prepared)
        {
            var outcome = prepared.Outcome switch
            {
                AgentUpdateOutcome.AgentNotFound => UpdateDispatchOutcome.AgentNotFound,
                AgentUpdateOutcome.AgentRevoked => UpdateDispatchOutcome.AgentRevoked,
                AgentUpdateOutcome.PackageNotFound => UpdateDispatchOutcome.PackageNotFound,
                AgentUpdateOutcome.WrongPlatform => UpdateDispatchOutcome.WrongPlatform,
                _ => UpdateDispatchOutcome.InProgress,
            };
            if (outcome != UpdateDispatchOutcome.AgentNotFound)
            {
                var details = Details(packageId, rolloutId);
                details["reason"] = ReasonOf(outcome);
                await audit.WriteAsync(
                    new AuditEvent(AuditAction.AgentUpdateRequested, false) { UserId = userId, AgentId = agentId, Details = details },
                    CancellationToken.None);
            }

            return new UpdateDispatch(outcome);
        }

        var update = prepared.Update!;
        var result = await commands.UpdateAgentAsync(tenant.TenantId, agentId, prepared.Request!, cancellationToken);
        var accepted = result.Reply is { Status: AgentReplyStatus.Ok, Acknowledged: true };
        var answer = result.Reply is { } reply ? reply.Status.ToString() : result.Failure.ToString();
        string? refusal = null;
        if (!accepted)
        {
            refusal = result.Reply?.Status switch
            {
                AgentReplyStatus.Busy => "run_in_progress",
                AgentReplyStatus.Disabled => "update_disabled",
                AgentReplyStatus.Unsupported => "agent_cannot_update",
                null when result.Failure is AgentCommandFailure.Offline or AgentCommandFailure.Disconnected => "agent_offline",
                null when result.Failure is AgentCommandFailure.TimedOut => "agent_timeout",
                _ => "agent_error",
            };
            await updates.MarkNotStartedAsync(update.Id, refusal, CancellationToken.None);
        }

        var auditDetails = Details(packageId, rolloutId);
        auditDetails["updateId"] = update.Id.ToString();
        auditDetails["fromVersion"] = update.FromVersion;
        auditDetails["result"] = answer;
        if (refusal is not null)
        {
            auditDetails["reason"] = refusal;
        }

        await audit.WriteAsync(
            new AuditEvent(AuditAction.AgentUpdateRequested, accepted) { UserId = userId, AgentId = agentId, Target = update.ToVersion, Details = auditDetails },
            CancellationToken.None);
        return new UpdateDispatch(accepted ? UpdateDispatchOutcome.Accepted : UpdateDispatchOutcome.Refused, update, refusal);
    }

    private static Dictionary<string, string> Details(Guid packageId, Guid? rolloutId)
    {
        var details = new Dictionary<string, string>(StringComparer.Ordinal) { ["packageId"] = packageId.ToString() };
        if (rolloutId is { } rollout)
        {
            details["rolloutId"] = rollout.ToString();
        }

        return details;
    }

    private static string ReasonOf(UpdateDispatchOutcome outcome) => outcome switch
    {
        UpdateDispatchOutcome.PackageNotFound => "package_not_found",
        UpdateDispatchOutcome.AgentRevoked => "agent_revoked",
        UpdateDispatchOutcome.WrongPlatform => "package_wrong_platform",
        UpdateDispatchOutcome.InProgress => "update_in_progress",
        _ => "refused",
    };
}
