using BackupHub.Domain.Jobs;

namespace BackupHub.Application.Jobs;

/// <summary>A job template as the API shows it; <c>BuiltIn</c> ones are read-only and have no dates.</summary>
public sealed record JobTemplateDto(
    Guid Id,
    bool BuiltIn,
    string? Key,
    string Name,
    string? Description,
    IReadOnlyList<TemplateParameter> Parameters,
    JobTemplateDefinition Definition,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? UpdatedAt);

public enum JobTemplateOutcome
{
    Done,
    NotFound,

    /// <summary>The fields are invalid: see <see cref="JobTemplateResult.Errors"/>.</summary>
    Invalid,

    /// <summary>Another template of the tenant has this name (compared without case).</summary>
    DuplicateName,

    /// <summary>A built-in template cannot be changed or deleted.</summary>
    BuiltIn,

    /// <summary>The tenant has <see cref="JobTemplate.MaxPerTenant"/> templates.</summary>
    LimitReached,
}

public sealed record JobTemplateResult(JobTemplateOutcome Outcome, JobTemplateDto? Template = null, IReadOnlyDictionary<string, string[]>? Errors = null)
{
    public static JobTemplateResult Of(JobTemplateOutcome outcome) => new(outcome);
}

/// <summary>
/// How a template is applied: to these agents, or to the active agents of a group, on one destination. <c>Name</c>
/// defaults to the template's, <c>Values</c> are the parameters.
/// </summary>
public sealed record ApplyTemplateInput(
    IReadOnlyList<Guid>? AgentIds,
    Guid? GroupId,
    Guid? DestinationId,
    string? Name,
    bool? Enabled,
    IReadOnlyDictionary<string, string>? Values);

public enum ApplyTemplateOutcome
{
    /// <summary>One job per agent was created.</summary>
    Done,

    TemplateNotFound,

    /// <summary>The request itself is wrong (no agent, group unknown or empty, destination missing, values): see <see cref="ApplyTemplateResult.Errors"/>.</summary>
    Invalid,

    /// <summary>At least one agent refused the job: nothing was created, <see cref="ApplyTemplateResult.Failures"/> says why for each.</summary>
    Refused,

    /// <summary>A job failed after the checks passed (a concurrent change): the jobs already created are in the result.</summary>
    Partial,
}

/// <summary>Why an agent got no job: the <see cref="JobOutcome"/> and the invalid fields.</summary>
public sealed record ApplyFailure(Guid AgentId, string AgentName, JobOutcome Outcome, IReadOnlyDictionary<string, string[]>? Errors);

/// <param name="Repositories">Repositories created for the first job of an agent on the destination, with their password, shown this once.</param>
public sealed record ApplyTemplateResult(
    ApplyTemplateOutcome Outcome,
    IReadOnlyList<BackupJobDto>? Jobs = null,
    IReadOnlyList<ApplyFailure>? Failures = null,
    IReadOnlyList<CreatedRepository>? Repositories = null,
    IReadOnlyDictionary<string, string[]>? Errors = null);

/// <summary>A repository created while applying a template, for one agent.</summary>
public sealed record CreatedRepository(Guid AgentId, NewRepository Repository);

/// <summary>Job templates of the tenant in scope (S19), plus the built-in ones.</summary>
public interface IJobTemplates
{
    /// <summary>Built-in templates first, then the tenant's by name.</summary>
    Task<IReadOnlyList<JobTemplateDto>> ListAsync(CancellationToken cancellationToken);

    Task<JobTemplateDto?> GetAsync(Guid id, CancellationToken cancellationToken);

    Task<JobTemplateResult> CreateAsync(JobTemplateInput input, Guid userId, CancellationToken cancellationToken);

    Task<JobTemplateResult> UpdateAsync(Guid id, JobTemplateInput input, Guid userId, CancellationToken cancellationToken);

    Task<JobTemplateOutcome> DeleteAsync(Guid id, Guid userId, CancellationToken cancellationToken);

    /// <summary>
    /// Creates one job per agent. All or nothing: every job is checked first (<c>validateOnly</c>), and when one agent
    /// refuses, none is created.
    /// </summary>
    Task<ApplyTemplateResult> ApplyAsync(Guid id, ApplyTemplateInput input, Guid userId, CancellationToken cancellationToken);
}
