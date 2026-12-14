using BackupHub.Application.Audit;
using BackupHub.Application.Jobs;
using BackupHub.Domain.Agents;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Jobs;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BackupHub.Infrastructure.Jobs;

/// <summary>
/// Job templates of the tenant in scope (S19: global query filter), and the built-in ones. Applying a template builds one
/// <see cref="JobInput"/> per agent and goes through <see cref="IBackupJobs"/>, so every rule of a job (roots S4,
/// declared hooks, name, destination) applies to each of them; nothing is created unless all of them pass.
/// </summary>
internal sealed class EfJobTemplates(
    BackupHubDbContext db,
    TimeProvider timeProvider,
    IAuditLog audit,
    IBackupJobs jobs) : IJobTemplates
{
    private const int MaxAgentsPerApplication = 100;

    public async Task<IReadOnlyList<JobTemplateDto>> ListAsync(CancellationToken cancellationToken)
    {
        var stored = await db.JobTemplates.AsNoTracking().OrderBy(t => t.Name).ThenBy(t => t.Id).ToListAsync(cancellationToken);
        return [.. BuiltInJobTemplates.All.Select(ToDto), .. stored.Select(ToDto)];
    }

    public async Task<JobTemplateDto?> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        if (BuiltInJobTemplates.Find(id) is { } builtIn)
        {
            return ToDto(builtIn);
        }

        var template = await db.JobTemplates.AsNoTracking().SingleOrDefaultAsync(t => t.Id == id, cancellationToken);
        return template is null ? null : ToDto(template);
    }

    public async Task<JobTemplateResult> CreateAsync(JobTemplateInput input, Guid userId, CancellationToken cancellationToken)
    {
        if (!JobTemplate.TryValidate(input, out var valid, out var errors))
        {
            return new JobTemplateResult(JobTemplateOutcome.Invalid, Errors: errors);
        }

        if (await db.JobTemplates.CountAsync(cancellationToken) >= JobTemplate.MaxPerTenant)
        {
            return JobTemplateResult.Of(JobTemplateOutcome.LimitReached);
        }

        if (await NameTakenAsync(valid!.Name, null, cancellationToken))
        {
            return JobTemplateResult.Of(JobTemplateOutcome.DuplicateName);
        }

        var now = timeProvider.GetUtcNow();
        var template = JobTemplate.Create(Guid.CreateVersion7(now), valid, now);
        db.JobTemplates.Add(template);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // The unique name index refused a concurrent request; any other failure is rethrown.
            if (await NameTakenAfterFailureAsync(valid.Name, null, cancellationToken))
            {
                return JobTemplateResult.Of(JobTemplateOutcome.DuplicateName);
            }

            throw;
        }

        await WriteAuditAsync(AuditAction.JobTemplateCreated, userId, template.Name, template.Id, null);
        return new JobTemplateResult(JobTemplateOutcome.Done, ToDto(template));
    }

    public async Task<JobTemplateResult> UpdateAsync(Guid id, JobTemplateInput input, Guid userId, CancellationToken cancellationToken)
    {
        if (BuiltInJobTemplates.Find(id) is not null)
        {
            return JobTemplateResult.Of(JobTemplateOutcome.BuiltIn);
        }

        var template = await db.JobTemplates.SingleOrDefaultAsync(t => t.Id == id, cancellationToken);
        if (template is null)
        {
            return JobTemplateResult.Of(JobTemplateOutcome.NotFound);
        }

        if (!JobTemplate.TryValidate(input, out var valid, out var errors))
        {
            return new JobTemplateResult(JobTemplateOutcome.Invalid, Errors: errors);
        }

        if (await NameTakenAsync(valid!.Name, id, cancellationToken))
        {
            return JobTemplateResult.Of(JobTemplateOutcome.DuplicateName);
        }

        template.Apply(valid, timeProvider.GetUtcNow());
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // The unique name index refused a concurrent request; any other failure is rethrown.
            if (await NameTakenAfterFailureAsync(valid.Name, id, cancellationToken))
            {
                return JobTemplateResult.Of(JobTemplateOutcome.DuplicateName);
            }

            throw;
        }

        await WriteAuditAsync(AuditAction.JobTemplateUpdated, userId, template.Name, template.Id, null);
        return new JobTemplateResult(JobTemplateOutcome.Done, ToDto(template));
    }

    public async Task<JobTemplateOutcome> DeleteAsync(Guid id, Guid userId, CancellationToken cancellationToken)
    {
        if (BuiltInJobTemplates.Find(id) is not null)
        {
            return JobTemplateOutcome.BuiltIn;
        }

        var template = await db.JobTemplates.SingleOrDefaultAsync(t => t.Id == id, cancellationToken);
        if (template is null)
        {
            return JobTemplateOutcome.NotFound;
        }

        db.JobTemplates.Remove(template);
        await db.SaveChangesAsync(cancellationToken);
        await WriteAuditAsync(AuditAction.JobTemplateDeleted, userId, template.Name, template.Id, null);
        return JobTemplateOutcome.Done;
    }

    public async Task<ApplyTemplateResult> ApplyAsync(Guid id, ApplyTemplateInput input, Guid userId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var template = await GetAsync(id, cancellationToken);
        if (template is null)
        {
            return new ApplyTemplateResult(ApplyTemplateOutcome.TemplateNotFound);
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (input.DestinationId is not { } destinationId || destinationId == Guid.Empty)
        {
            errors["destinationId"] = ["The destination is required."];
        }

        var targets = await ResolveAgentsAsync(input, errors, cancellationToken);
        var name = string.IsNullOrWhiteSpace(input.Name) ? template.Name : input.Name.Trim();
        JobTemplateDefinition? definition = null;
        if (errors.Count == 0
            && !JobTemplate.TryExpand(template.Parameters, template.Definition, input.Values, out definition, out var expandErrors))
        {
            foreach (var (field, messages) in expandErrors)
            {
                errors[field] = messages;
            }
        }

        if (errors.Count > 0)
        {
            return new ApplyTemplateResult(ApplyTemplateOutcome.Invalid, Errors: errors);
        }

        var expanded = new JobInput(
            name,
            input.Enabled ?? true,
            definition!.Sources,
            definition.Excludes,
            definition.Bandwidth,
            definition.Schedule,
            definition.Retention,
            definition.Hooks,
            definition.Alerts,
            definition.DockerConsistency);

        // First pass: every agent is checked, nothing is written. A refusal of one agent stops the whole application.
        var failures = new List<ApplyFailure>();
        foreach (var agent in targets)
        {
            var check = await jobs.CreateAsync(agent.Id, input.DestinationId!.Value, expanded, userId, cancellationToken, validateOnly: true);
            if (check.Outcome != JobOutcome.Done)
            {
                failures.Add(new ApplyFailure(agent.Id, agent.Name, check.Outcome, check.Errors));
            }
        }

        if (failures.Count > 0)
        {
            return new ApplyTemplateResult(ApplyTemplateOutcome.Refused, Failures: failures);
        }

        var created = new List<BackupJobDto>();
        var repositories = new List<CreatedRepository>();
        foreach (var agent in targets)
        {
            var result = await jobs.CreateAsync(agent.Id, input.DestinationId!.Value, expanded, userId, cancellationToken);
            if (result.Outcome != JobOutcome.Done)
            {
                // Only a concurrent change gets here (a name or an agent changed since the check): report what exists.
                failures.Add(new ApplyFailure(agent.Id, agent.Name, result.Outcome, result.Errors));
                continue;
            }

            created.Add(result.Job!);
            if (result.NewRepository is { } repository)
            {
                repositories.Add(new CreatedRepository(agent.Id, repository));
            }
        }

        await WriteAuditAsync(
            AuditAction.JobTemplateApplied,
            userId,
            template.Name,
            template.Id,
            new Dictionary<string, string>
            {
                ["agents"] = targets.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["jobs"] = created.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
            });
        return new ApplyTemplateResult(failures.Count == 0 ? ApplyTemplateOutcome.Done : ApplyTemplateOutcome.Partial, created, failures.Count == 0 ? null : failures, repositories);
    }

    /// <summary>The agents of the request in the tenant, active, without duplicates; the errors say what is wrong.</summary>
    private async Task<List<Agent>> ResolveAgentsAsync(ApplyTemplateInput input, Dictionary<string, string[]> errors, CancellationToken cancellationToken)
    {
        var hasAgents = input.AgentIds is { Count: > 0 };
        if (hasAgents == (input.GroupId is not null))
        {
            errors["agents"] = ["Give agentIds or groupId, one of the two."];
            return [];
        }

        List<Guid> wanted;
        if (input.GroupId is { } groupId)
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
            wanted = [.. input.AgentIds!.Distinct()];
        }

        if (wanted.Count > MaxAgentsPerApplication)
        {
            errors["agents"] = [$"{MaxAgentsPerApplication} agents at most."];
            return [];
        }

        var agents = await db.Agents.AsNoTracking().Where(a => wanted.Contains(a.Id)).OrderBy(a => a.Name).ThenBy(a => a.Id).ToListAsync(cancellationToken);
        if (input.GroupId is null)
        {
            // Named agents must exist and be active; a group only applies to its active agents.
            var problems = wanted.Where(w => !agents.Any(a => a.Id == w && a.Status == AgentStatus.Active)).Select(w => w.ToString()).ToArray();
            if (problems.Length > 0)
            {
                errors["agentIds"] = [.. problems];
                return [];
            }
        }
        else
        {
            agents = [.. agents.Where(a => a.Status == AgentStatus.Active)];
        }

        if (agents.Count == 0)
        {
            errors["agents"] = ["No active agent to apply the template to."];
        }

        return agents;
    }

    private Task<bool> NameTakenAsync(string name, Guid? exceptId, CancellationToken cancellationToken)
    {
        var lowered = name.ToLowerInvariant();
#pragma warning disable CA1862 // Translated to lower(...) in SQL: StringComparison cannot be translated.
        return db.JobTemplates.AnyAsync(t => t.Id != exceptId && t.Name.ToLower() == lowered, cancellationToken);
#pragma warning restore CA1862
    }

    /// <summary>After a failed save: was it the unique name index (a concurrent request)?</summary>
    private async Task<bool> NameTakenAfterFailureAsync(string name, Guid? exceptId, CancellationToken cancellationToken)
    {
        db.ChangeTracker.Clear();
        return await NameTakenAsync(name, exceptId, cancellationToken);
    }

    private Task WriteAuditAsync(AuditAction action, Guid userId, string name, Guid templateId, Dictionary<string, string>? extra)
    {
        var details = new Dictionary<string, string> { ["templateId"] = templateId.ToString() };
        foreach (var (key, value) in extra ?? [])
        {
            details[key] = value;
        }

        return audit.WriteAsync(new AuditEvent(action, true) { UserId = userId, Target = name, Details = details }, CancellationToken.None);
    }

    private static JobTemplateDto ToDto(BuiltInJobTemplate template) =>
        new(template.Id, true, template.Key, template.Name, template.Description, template.Parameters, template.Definition, null, null);

    private static JobTemplateDto ToDto(JobTemplate template) =>
        new(template.Id, false, null, template.Name, template.Description, template.Parameters, template.Definition, template.CreatedAt, template.UpdatedAt);
}
