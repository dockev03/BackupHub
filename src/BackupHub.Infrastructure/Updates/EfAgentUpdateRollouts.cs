using System.Globalization;
using BackupHub.Application.Audit;
using BackupHub.Application.Tenants;
using BackupHub.Application.Updates;
using BackupHub.Domain.Agents;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Updates;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BackupHub.Infrastructure.Updates;

/// <summary>
/// Rollouts of agent updates of the tenant in scope (10b-3, F41, S19: global query filter). The engine
/// (<see cref="AgentUpdateRollout.Decide"/>) is pure; this class only loads the targets and the state of their updates,
/// asks each agent of the wave through <see cref="IAgentUpdateDispatcher"/> and saves. The dispatcher shares the context
/// and clears its tracker, so nothing is kept tracked across a dispatch: each target is reloaded to be changed.
/// </summary>
internal sealed class EfAgentUpdateRollouts(
    BackupHubDbContext db,
    ITenantContext tenant,
    IAuditLog audit,
    IAgentUpdateDispatcher dispatcher,
    IAgentUpdateRolloutSignal signal,
    TimeProvider timeProvider) : IAgentUpdateRollouts
{
    public const int MaxListed = 100;

    private const int MaxStepsPerPass = 1000;

    /// <summary>The agent could not be asked now: the target is skipped, not failed, and the rollout goes on.</summary>
    private static readonly HashSet<string> SkippingRefusals = new(StringComparer.Ordinal) { "agent_offline", "run_in_progress" };

    public async Task<AgentUpdateRolloutCreation> CreateAsync(AgentUpdateRolloutRequest request, Guid userId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var package = await db.AgentUpdatePackages.AsNoTracking().SingleOrDefaultAsync(p => p.Id == request.PackageId, cancellationToken);
        if (package is null)
        {
            return new AgentUpdateRolloutCreation(RolloutCreateOutcome.PackageNotFound);
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (!AgentUpdateRollout.TryValidateWaveSize(request.WaveSize))
        {
            errors["waveSize"] = [$"1 to {AgentUpdateRollout.MaxWaveSize}."];
        }

        var agents = await ResolveAgentsAsync(request, errors, cancellationToken);
        if (errors.Count > 0)
        {
            return new AgentUpdateRolloutCreation(RolloutCreateOutcome.InvalidTargets, Errors: errors);
        }

        var skipped = new List<(Agent Agent, string Reason)>();
        var eligible = new List<Agent>();
        foreach (var agent in agents)
        {
            if (agent.Status == AgentStatus.Revoked)
            {
                skipped.Add((agent, "agent_revoked"));
            }
            else if (!string.Equals(AgentUpdatePackage.RidOf(agent.Os, agent.Arch), package.Rid, StringComparison.Ordinal))
            {
                skipped.Add((agent, "package_wrong_platform"));
            }
            else
            {
                eligible.Add(agent);
            }
        }

        if (eligible.Count == 0)
        {
            return new AgentUpdateRolloutCreation(
                RolloutCreateOutcome.NoEligibleAgent,
                Skipped: [.. skipped.Select(s => new AgentUpdateRolloutTargetDto(s.Agent.Id, s.Agent.Name, 0, RolloutTargetState.Skipped, s.Reason, null, null, null))]);
        }

        var now = timeProvider.GetUtcNow();
        var rollout = AgentUpdateRollout.Create(
            Guid.CreateVersion7(now), tenant.TenantId, package, request.GroupId, request.WaveSize, request.PilotFirst, request.HaltOnFailure, userId, now);
        var waves = AgentUpdateRollout.AssignWaves(eligible.Count, request.WaveSize, request.PilotFirst);
        var targets = eligible.Select((agent, i) => AgentUpdateRolloutTarget.Create(rollout.Id, tenant.TenantId, agent.Id, waves[i]))
            .Concat(skipped.Select(s => AgentUpdateRolloutTarget.Create(rollout.Id, tenant.TenantId, s.Agent.Id, 0, s.Reason)))
            .ToList();
        try
        {
            db.AgentUpdateRollouts.Add(rollout);
            db.AgentUpdateRolloutTargets.AddRange(targets);
            await db.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            db.ChangeTracker.Clear();
        }

        var details = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["rolloutId"] = rollout.Id.ToString(),
            ["packageId"] = package.Id.ToString(),
            ["agents"] = eligible.Count.ToString(CultureInfo.InvariantCulture),
            ["skipped"] = skipped.Count.ToString(CultureInfo.InvariantCulture),
            ["waveSize"] = rollout.WaveSize.ToString(CultureInfo.InvariantCulture),
            ["pilotFirst"] = rollout.PilotFirst ? "true" : "false",
            ["haltOnFailure"] = rollout.HaltOnFailure ? "true" : "false",
        };
        if (request.GroupId is { } group)
        {
            details["groupId"] = group.ToString();
        }

        await audit.WriteAsync(
            new AuditEvent(AuditAction.AgentUpdateRolloutRequested, true) { UserId = userId, Target = rollout.Version, Details = details },
            CancellationToken.None);
        signal.Wake();
        return new AgentUpdateRolloutCreation(RolloutCreateOutcome.Created, await GetAsync(rollout.Id, cancellationToken));
    }

    public async Task<IReadOnlyList<AgentUpdateRolloutDto>> ListAsync(int limit, CancellationToken cancellationToken)
    {
        var rollouts = await db.AgentUpdateRollouts.AsNoTracking().OrderByDescending(r => r.RequestedAt).ThenByDescending(r => r.Id)
            .Take(Math.Clamp(limit, 1, MaxListed)).ToListAsync(cancellationToken);
        if (rollouts.Count == 0)
        {
            return [];
        }

        var ids = rollouts.Select(r => r.Id).ToList();
        var targets = await db.AgentUpdateRolloutTargets.AsNoTracking().Where(t => ids.Contains(t.RolloutId)).ToListAsync(cancellationToken);
        var statuses = await StatusesAsync(targets, cancellationToken);
        return [.. rollouts.Select(r => ToDto(r, [.. targets.Where(t => t.RolloutId == r.Id)], statuses, null, null))];
    }

    public async Task<AgentUpdateRolloutDto?> GetAsync(Guid rolloutId, CancellationToken cancellationToken)
    {
        var rollout = await db.AgentUpdateRollouts.AsNoTracking().SingleOrDefaultAsync(r => r.Id == rolloutId, cancellationToken);
        if (rollout is null)
        {
            return null;
        }

        var targets = await db.AgentUpdateRolloutTargets.AsNoTracking().Where(t => t.RolloutId == rolloutId).ToListAsync(cancellationToken);
        var statuses = await StatusesAsync(targets, cancellationToken);
        var agentIds = targets.Select(t => t.AgentId).ToList();
        var names = await db.Agents.AsNoTracking().Where(a => agentIds.Contains(a.Id)).ToDictionaryAsync(a => a.Id, a => a.Name, cancellationToken);
        var updateIds = targets.Where(t => t.UpdateId is not null).Select(t => t.UpdateId!.Value).ToList();
        var reasons = await db.AgentUpdates.AsNoTracking().Where(u => updateIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.Reason, cancellationToken);
        return ToDto(rollout, targets, statuses, names, reasons);
    }

    public async Task<AgentUpdateRolloutCancellation> CancelAsync(Guid rolloutId, Guid userId, CancellationToken cancellationToken)
    {
        string version;
        var skipped = 0;
        try
        {
            var rollout = await db.AgentUpdateRollouts.SingleOrDefaultAsync(r => r.Id == rolloutId, cancellationToken);
            if (rollout is null)
            {
                return new AgentUpdateRolloutCancellation(RolloutCancelOutcome.NotFound);
            }

            var now = timeProvider.GetUtcNow();
            if (!rollout.Cancel(now))
            {
                return new AgentUpdateRolloutCancellation(RolloutCancelOutcome.NotRunning);
            }

            version = rollout.Version;
            foreach (var target in await db.AgentUpdateRolloutTargets.Where(t => t.RolloutId == rolloutId && t.State == RolloutTargetState.Waiting).ToListAsync(cancellationToken))
            {
                skipped += target.Skip("rollout_cancelled") ? 1 : 0;
            }

            await db.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            db.ChangeTracker.Clear();
        }

        await audit.WriteAsync(
            new AuditEvent(AuditAction.AgentUpdateRolloutCancelled, true)
            {
                UserId = userId,
                Target = version,
                Details = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["rolloutId"] = rolloutId.ToString(),
                    ["skipped"] = skipped.ToString(CultureInfo.InvariantCulture),
                },
            },
            CancellationToken.None);
        return new AgentUpdateRolloutCancellation(RolloutCancelOutcome.Cancelled, await GetAsync(rolloutId, cancellationToken));
    }

    public async Task<int> AdvanceAsync(CancellationToken cancellationToken)
    {
        var running = await db.AgentUpdateRollouts.AsNoTracking().Where(r => r.Status == AgentUpdateRolloutStatus.Running)
            .OrderBy(r => r.RequestedAt).Select(r => r.Id).ToListAsync(cancellationToken);
        foreach (var id in running)
        {
            await AdvanceOneAsync(id, cancellationToken);
        }

        return running.Count;
    }

    private async Task AdvanceOneAsync(Guid rolloutId, CancellationToken cancellationToken)
    {
        for (var step = 0; step < MaxStepsPerPass; step++)
        {
            db.ChangeTracker.Clear();
            var rollout = await db.AgentUpdateRollouts.AsNoTracking().SingleOrDefaultAsync(r => r.Id == rolloutId, cancellationToken);
            if (rollout is null || rollout.IsFinished)
            {
                return;
            }

            var targets = await db.AgentUpdateRolloutTargets.AsNoTracking().Where(t => t.RolloutId == rolloutId).ToListAsync(cancellationToken);
            var statuses = await StatusesAsync(targets, cancellationToken);

            var views = targets.Select(t => new RolloutTargetView(
                t.Wave, t.State, t.State == RolloutTargetState.Started && t.UpdateId is { } u && statuses.TryGetValue(u, out var s) ? s : null)).ToList();
            var next = AgentUpdateRollout.Decide(rollout.HaltOnFailure, views);
            switch (next.Kind)
            {
                case RolloutStepKind.Wait:
                    return;
                case RolloutStepKind.Halt:
                    await FinishAsync(rolloutId, halted: true, cancellationToken);
                    return;
                case RolloutStepKind.Complete:
                    await FinishAsync(rolloutId, halted: false, cancellationToken);
                    return;
                default:
                    if (!await DispatchWaveAsync(rollout, [.. targets.Where(t => t.State == RolloutTargetState.Waiting && t.Wave == next.Wave)], cancellationToken))
                    {
                        return;
                    }

                    break;
            }
        }
    }

    /// <summary>Asks every waiting agent of the wave. False when the rollout was stopped meanwhile.</summary>
    private async Task<bool> DispatchWaveAsync(AgentUpdateRollout rollout, List<AgentUpdateRolloutTarget> wave, CancellationToken cancellationToken)
    {
        // Always in the same order (by name): what an administrator sees is what happens.
        var ids = wave.Select(t => t.AgentId).ToList();
        var names = await db.Agents.AsNoTracking().Where(a => ids.Contains(a.Id)).ToDictionaryAsync(a => a.Id, a => a.Name, cancellationToken);
        foreach (var waiting in wave.OrderBy(t => names.GetValueOrDefault(t.AgentId), StringComparer.OrdinalIgnoreCase).ThenBy(t => t.AgentId))
        {
            // A cancel may come between two agents: it must not be undone.
            if (!await db.AgentUpdateRollouts.AsNoTracking().AnyAsync(r => r.Id == rollout.Id && r.Status == AgentUpdateRolloutStatus.Running, cancellationToken))
            {
                return false;
            }

            var result = await dispatcher.DispatchAsync(waiting.AgentId, rollout.PackageId, rollout.RequestedBy, rollout.Id, cancellationToken);
            await UpdateTargetAsync(
                rollout.Id,
                waiting.AgentId,
                target =>
                {
                    switch (result.Outcome)
                    {
                        case UpdateDispatchOutcome.Accepted:
                            target.Start(result.Update!.Id);
                            break;
                        case UpdateDispatchOutcome.Refused when !SkippingRefusals.Contains(result.Refusal ?? string.Empty):
                            // The agent refused (update disabled, too old, error...): counted as a failed update.
                            target.Start(result.Update!.Id);
                            break;
                        case UpdateDispatchOutcome.Refused:
                            target.Skip(result.Refusal!, result.Update!.Id);
                            break;
                        case UpdateDispatchOutcome.AgentRevoked:
                            target.Skip("agent_revoked");
                            break;
                        case UpdateDispatchOutcome.WrongPlatform:
                            target.Skip("package_wrong_platform");
                            break;
                        case UpdateDispatchOutcome.InProgress:
                            target.Skip("update_in_progress");
                            break;
                        case UpdateDispatchOutcome.PackageNotFound:
                            target.Skip("package_not_found");
                            break;
                        default:
                            target.Skip("agent_not_found");
                            break;
                    }
                },
                cancellationToken);
        }

        return true;
    }

    private async Task UpdateTargetAsync(Guid rolloutId, Guid agentId, Action<AgentUpdateRolloutTarget> change, CancellationToken cancellationToken)
    {
        try
        {
            var target = await db.AgentUpdateRolloutTargets.SingleAsync(t => t.RolloutId == rolloutId && t.AgentId == agentId, cancellationToken);
            change(target);
            await db.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    /// <summary>Ends the rollout (halted by a failure, or completed) and skips what was not sent.</summary>
    private async Task FinishAsync(Guid rolloutId, bool halted, CancellationToken cancellationToken)
    {
        AgentUpdateRollout rollout;
        List<AgentUpdateRolloutTarget> targets;
        Dictionary<Guid, AgentUpdateStatus> statuses;
        try
        {
            rollout = await db.AgentUpdateRollouts.SingleAsync(r => r.Id == rolloutId, cancellationToken);
            targets = await db.AgentUpdateRolloutTargets.Where(t => t.RolloutId == rolloutId).ToListAsync(cancellationToken);
            statuses = await StatusesAsync(targets, cancellationToken);
            var now = timeProvider.GetUtcNow();
            if (!(halted ? rollout.Halt("update_failed", now) : rollout.Complete(now)))
            {
                return;
            }

            foreach (var target in targets.Where(t => t.State == RolloutTargetState.Waiting))
            {
                target.Skip("rollout_halted");
            }

            await db.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            db.ChangeTracker.Clear();
        }

        var counters = Counters(targets, statuses);
        await audit.WriteAsync(
            new AuditEvent(AuditAction.AgentUpdateRolloutFinished, counters.Failed == 0 && !halted)
            {
                Target = rollout.Version,
                Details = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["rolloutId"] = rolloutId.ToString(),
                    ["status"] = rollout.Status.ToString(),
                    ["reason"] = rollout.Reason ?? string.Empty,
                    ["succeeded"] = counters.Succeeded.ToString(CultureInfo.InvariantCulture),
                    ["failed"] = counters.Failed.ToString(CultureInfo.InvariantCulture),
                    ["skipped"] = counters.Skipped.ToString(CultureInfo.InvariantCulture),
                },
            },
            CancellationToken.None);
    }

    /// <summary>The agents of the request: the ones named (they must exist) or the active ones of the group.</summary>
    private async Task<List<Agent>> ResolveAgentsAsync(AgentUpdateRolloutRequest request, Dictionary<string, string[]> errors, CancellationToken cancellationToken)
    {
        var hasAgents = request.AgentIds is { Count: > 0 };
        if (hasAgents == (request.GroupId is not null))
        {
            errors["agents"] = ["Give agentIds or groupId, one of the two."];
            return [];
        }

        List<Guid> wanted;
        if (request.GroupId is { } groupId)
        {
            if (!await db.AgentLabels.AnyAsync(l => l.Id == groupId && l.Kind == AgentLabelKind.Group, cancellationToken))
            {
                errors["groupId"] = ["No such group."];
                return [];
            }

            wanted = await db.AgentLabelAssignments.Where(a => a.LabelId == groupId).Select(a => a.AgentId).ToListAsync(cancellationToken);
        }
        else
        {
            wanted = [.. request.AgentIds!.Distinct()];
        }

        if (wanted.Count > AgentUpdateRollout.MaxTargets)
        {
            errors["agents"] = [$"{AgentUpdateRollout.MaxTargets} agents at most."];
            return [];
        }

        var agents = await db.Agents.AsNoTracking().Where(a => wanted.Contains(a.Id)).OrderBy(a => a.Name).ThenBy(a => a.Id).ToListAsync(cancellationToken);
        if (request.GroupId is null)
        {
            var unknown = wanted.Where(w => agents.All(a => a.Id != w)).Select(w => w.ToString()).ToArray();
            if (unknown.Length > 0)
            {
                errors["agentIds"] = unknown;
                return [];
            }
        }
        else
        {
            // A group only applies to its active agents.
            agents = [.. agents.Where(a => a.Status == AgentStatus.Active)];
        }

        if (agents.Count == 0)
        {
            errors["agents"] = ["No agent to update."];
        }

        return agents;
    }

    private async Task<Dictionary<Guid, AgentUpdateStatus>> StatusesAsync(List<AgentUpdateRolloutTarget> targets, CancellationToken cancellationToken)
    {
        var updateIds = targets.Where(t => t.UpdateId is not null).Select(t => t.UpdateId!.Value).ToList();
        return updateIds.Count == 0
            ? []
            : await db.AgentUpdates.AsNoTracking().Where(u => updateIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.Status, cancellationToken);
    }

    private static AgentUpdateRolloutCounters Counters(List<AgentUpdateRolloutTarget> targets, Dictionary<Guid, AgentUpdateStatus> statuses)
    {
        int waiting = 0, inProgress = 0, succeeded = 0, failed = 0, skipped = 0;
        foreach (var target in targets)
        {
            switch (target.State)
            {
                case RolloutTargetState.Waiting:
                    waiting++;
                    break;
                case RolloutTargetState.Skipped:
                    skipped++;
                    break;
                default:
                    var status = target.UpdateId is { } id && statuses.TryGetValue(id, out var s) ? s : (AgentUpdateStatus?)null;
                    if (status == AgentUpdateStatus.Succeeded)
                    {
                        succeeded++;
                    }
                    else if (status is { } known && AgentUpdateRollout.IsFailure(known))
                    {
                        failed++;
                    }
                    else
                    {
                        inProgress++;
                    }

                    break;
            }
        }

        return new AgentUpdateRolloutCounters(targets.Count, waiting, inProgress, succeeded, failed, skipped);
    }

    private static AgentUpdateRolloutDto ToDto(
        AgentUpdateRollout rollout,
        List<AgentUpdateRolloutTarget> targets,
        Dictionary<Guid, AgentUpdateStatus> statuses,
        Dictionary<Guid, string>? names,
        Dictionary<Guid, string?>? reasons)
    {
        List<AgentUpdateRolloutTargetDto>? details = null;
        if (names is not null)
        {
            details =
            [
                .. targets.OrderBy(t => t.Wave).ThenBy(t => names.GetValueOrDefault(t.AgentId), StringComparer.OrdinalIgnoreCase).Select(t => new AgentUpdateRolloutTargetDto(
                    t.AgentId,
                    names.GetValueOrDefault(t.AgentId) ?? string.Empty,
                    t.Wave,
                    t.State,
                    t.SkipReason,
                    t.UpdateId,
                    t.UpdateId is { } id && statuses.TryGetValue(id, out var s) ? s : null,
                    t.UpdateId is { } rid ? reasons?.GetValueOrDefault(rid) : null)),
            ];
        }

        return new AgentUpdateRolloutDto(
            rollout.Id,
            rollout.PackageId,
            rollout.Version,
            rollout.GroupId,
            rollout.WaveSize,
            rollout.PilotFirst,
            rollout.HaltOnFailure,
            rollout.Status,
            rollout.Reason,
            rollout.RequestedBy,
            rollout.RequestedAt,
            rollout.FinishedAt,
            targets.Count == 0 ? 0 : targets.Max(t => t.Wave) + 1,
            Counters(targets, statuses),
            details);
    }
}
