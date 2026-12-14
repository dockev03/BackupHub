using System.Security.Claims;
using BackupHub.Application.Jobs;
using BackupHub.Domain.Jobs;
using BackupHub.Server.Auth;

namespace BackupHub.Server.Jobs;

/// <summary>
/// <c>/api/v1/job-templates</c> (F40): reading is open to every signed-in user, changes and applying a template are for
/// administrators. Applying creates one job per agent, all or nothing; the passwords of the repositories it creates are
/// returned once, like when a single job creates one (S5).
/// </summary>
internal static class JobTemplateEndpoints
{
    private const string Prefix = "/api/v1/job-templates";

    public static IEndpointRouteBuilder MapJobTemplateEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup(Prefix);
        group.MapGet(string.Empty, ListAsync).RequireAuthorization(AuthSetup.ReaderPolicy);
        group.MapGet("/{id:guid}", GetAsync).RequireAuthorization(AuthSetup.ReaderPolicy);
        group.MapPost(string.Empty, CreateAsync).RequireAuthorization(AuthSetup.AdminPolicy);
        group.MapPut("/{id:guid}", UpdateAsync).RequireAuthorization(AuthSetup.AdminPolicy);
        group.MapDelete("/{id:guid}", DeleteAsync).RequireAuthorization(AuthSetup.AdminPolicy);
        group.MapPost("/{id:guid}/apply", ApplyAsync).RequireAuthorization(AuthSetup.AdminPolicy);
        return endpoints;
    }

    private static async Task<IResult> ListAsync(IJobTemplates templates, CancellationToken cancellationToken) =>
        Results.Ok(await templates.ListAsync(cancellationToken));

    private static async Task<IResult> GetAsync(Guid id, IJobTemplates templates, CancellationToken cancellationToken) =>
        await templates.GetAsync(id, cancellationToken) is { } template ? Results.Ok(template) : Results.NotFound();

    private static async Task<IResult> CreateAsync(JobTemplateInput? request, HttpContext context, IJobTemplates templates, CancellationToken cancellationToken)
    {
        if (!TryUserId(context, out var userId))
        {
            return Results.Unauthorized();
        }

        var result = await templates.CreateAsync(request!, userId, cancellationToken);
        return result.Outcome == JobTemplateOutcome.Done ? Results.Created($"{Prefix}/{result.Template!.Id}", result.Template) : Refused(result);
    }

    private static async Task<IResult> UpdateAsync(Guid id, JobTemplateInput? request, HttpContext context, IJobTemplates templates, CancellationToken cancellationToken)
    {
        if (!TryUserId(context, out var userId))
        {
            return Results.Unauthorized();
        }

        var result = await templates.UpdateAsync(id, request!, userId, cancellationToken);
        return result.Outcome == JobTemplateOutcome.Done ? Results.Ok(result.Template) : Refused(result);
    }

    private static async Task<IResult> DeleteAsync(Guid id, HttpContext context, IJobTemplates templates, CancellationToken cancellationToken)
    {
        if (!TryUserId(context, out var userId))
        {
            return Results.Unauthorized();
        }

        var outcome = await templates.DeleteAsync(id, userId, cancellationToken);
        return outcome == JobTemplateOutcome.Done ? Results.NoContent() : Refused(JobTemplateResult.Of(outcome));
    }

    private static async Task<IResult> ApplyAsync(Guid id, ApplyTemplateRequest? request, HttpContext context, IJobTemplates templates, CancellationToken cancellationToken)
    {
        if (!TryUserId(context, out var userId))
        {
            return Results.Unauthorized();
        }

        var input = new ApplyTemplateInput(request?.AgentIds, request?.GroupId, request?.DestinationId, request?.Name, request?.Enabled, request?.Values);
        var result = await templates.ApplyAsync(id, input, userId, cancellationToken);

        // The response may carry repository passwords: no cache may keep it.
        context.Response.Headers.CacheControl = "no-store";
        return result.Outcome switch
        {
            ApplyTemplateOutcome.Done => Results.Json(ToResponse(result), statusCode: StatusCodes.Status201Created),
            ApplyTemplateOutcome.Partial => Results.Json(ToResponse(result), statusCode: StatusCodes.Status207MultiStatus),
            ApplyTemplateOutcome.TemplateNotFound => Results.NotFound(),
            ApplyTemplateOutcome.Invalid => Results.ValidationProblem(new Dictionary<string, string[]>(result.Errors ?? new Dictionary<string, string[]>())),
            _ => Results.Json(
                new ApplyRefusedResponse(TemplateErrorCodes.ApplyRefused, [.. result.Failures!.Select(ToFailure)]),
                statusCode: StatusCodes.Status409Conflict),
        };
    }

    private static ApplyTemplateResponse ToResponse(ApplyTemplateResult result) =>
        new(
            result.Jobs ?? [],
            [.. (result.Repositories ?? []).Select(r => new AppliedRepositoryResponse(r.AgentId, r.Repository.Id, r.Repository.Path, r.Repository.Password))],
            [.. (result.Failures ?? []).Select(ToFailure)]);

    private static ApplyFailureResponse ToFailure(ApplyFailure failure) =>
        new(failure.AgentId, failure.AgentName, FailureCode(failure.Outcome), failure.Errors);

    private static string FailureCode(JobOutcome outcome) => outcome switch
    {
        JobOutcome.Invalid => "invalid",
        JobOutcome.DuplicateName => JobErrorCodes.NameTaken,
        JobOutcome.AgentNotFound => JobErrorCodes.AgentNotFound,
        JobOutcome.AgentRevoked => JobErrorCodes.AgentRevoked,
        JobOutcome.DestinationNotFound => JobErrorCodes.DestinationNotFound,
        JobOutcome.DestinationNotConnected => JobErrorCodes.DestinationNotConnected,
        JobOutcome.SourceOutsideRoots => JobErrorCodes.SourceOutsideRoots,
        JobOutcome.HookUnknown => JobErrorCodes.HookUnknown,
        JobOutcome.DatabaseInstanceUnknown => JobErrorCodes.DatabaseInstanceUnknown,
        JobOutcome.ComposeProjectUnknown => JobErrorCodes.ComposeProjectUnknown,
        _ => "refused",
    };

    private static IResult Refused(JobTemplateResult result) => result.Outcome switch
    {
        JobTemplateOutcome.NotFound => Results.NotFound(),
        JobTemplateOutcome.Invalid => Results.ValidationProblem(new Dictionary<string, string[]>(result.Errors ?? new Dictionary<string, string[]>())),
        JobTemplateOutcome.DuplicateName => Problem(StatusCodes.Status409Conflict, TemplateErrorCodes.NameTaken, "Another template has this name."),
        JobTemplateOutcome.BuiltIn => Problem(StatusCodes.Status409Conflict, TemplateErrorCodes.BuiltIn, "A built-in template cannot be changed or deleted: create a template from it."),
        JobTemplateOutcome.LimitReached => Problem(StatusCodes.Status409Conflict, TemplateErrorCodes.LimitReached, "The limit of templates is reached."),
        _ => Results.BadRequest(),
    };

    private static IResult Problem(int status, string code, string title) =>
        Results.Problem(statusCode: status, title: title, extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = code });

    private static bool TryUserId(HttpContext context, out Guid userId) =>
        Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out userId);
}

/// <param name="AgentIds">The agents to apply the template to; or <c>GroupId</c>, the active agents of a group.</param>
/// <param name="Name">The job name; absent: the template's.</param>
/// <param name="Values">The parameters of the template, by name; absent ones take their default.</param>
internal sealed record ApplyTemplateRequest(
    IReadOnlyList<Guid>? AgentIds,
    Guid? GroupId,
    Guid? DestinationId,
    string? Name,
    bool? Enabled,
    IReadOnlyDictionary<string, string>? Values);

/// <param name="Password">The restic password, shown this once: the user keeps it outside the application.</param>
internal sealed record AppliedRepositoryResponse(Guid AgentId, Guid RepositoryId, string Path, string Password);

internal sealed record ApplyFailureResponse(Guid AgentId, string AgentName, string Code, IReadOnlyDictionary<string, string[]>? Errors);

/// <param name="Failures">Empty unless the answer is 207: the jobs of the agents that failed after the checks.</param>
internal sealed record ApplyTemplateResponse(IReadOnlyList<BackupJobDto> Jobs, IReadOnlyList<AppliedRepositoryResponse> Repositories, IReadOnlyList<ApplyFailureResponse> Failures);

internal sealed record ApplyRefusedResponse(string Code, IReadOnlyList<ApplyFailureResponse> Failures);

internal static class TemplateErrorCodes
{
    public const string NameTaken = "template_name_taken";
    public const string BuiltIn = "template_builtin";
    public const string LimitReached = "template_limit_reached";
    public const string ApplyRefused = "template_apply_refused";
}
