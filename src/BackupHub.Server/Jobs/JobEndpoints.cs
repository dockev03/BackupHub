using System.Security.Claims;
using BackupHub.Application.Jobs;
using BackupHub.Domain.Alerts;
using BackupHub.Domain.Jobs;
using BackupHub.Server.Auth;

namespace BackupHub.Server.Jobs;

/// <summary>
/// <c>/api/v1/jobs</c>: backup jobs with their schedule and retention. Reading is open to every signed-in user,
/// changes are for administrators; another tenant's job, agent or destination is not found (S19). A creation that
/// creates the repository of the agent on the destination returns its password, once (SECURITY.md S5).
/// </summary>
internal static class JobEndpoints
{
    private const string Prefix = "/api/v1/jobs";

    public static IEndpointRouteBuilder MapJobEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup(Prefix);
        group.MapGet(string.Empty, ListAsync).RequireAuthorization(AuthSetup.ReaderPolicy);
        group.MapGet("/{id:guid}", GetAsync).RequireAuthorization(AuthSetup.ReaderPolicy);
        group.MapPost(string.Empty, CreateAsync).RequireAuthorization(AuthSetup.AdminPolicy);
        group.MapPut("/{id:guid}", UpdateAsync).RequireAuthorization(AuthSetup.AdminPolicy);
        group.MapDelete("/{id:guid}", DeleteAsync).RequireAuthorization(AuthSetup.AdminPolicy);
        return endpoints;
    }

    private static async Task<IResult> ListAsync(Guid? agentId, IBackupJobs jobs, CancellationToken cancellationToken) =>
        Results.Ok(await jobs.ListAsync(agentId, cancellationToken));

    private static async Task<IResult> GetAsync(Guid id, IBackupJobs jobs, CancellationToken cancellationToken) =>
        await jobs.GetAsync(id, cancellationToken) is { } job ? Results.Ok(job) : Results.NotFound();

    private static async Task<IResult> CreateAsync(CreateJobRequest? request, HttpContext context, IBackupJobs jobs, CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (request?.AgentId is not { } agentId || agentId == Guid.Empty)
        {
            errors["agentId"] = ["The agent is required."];
        }

        if (request?.DestinationId is not { } destinationId || destinationId == Guid.Empty)
        {
            errors["destinationId"] = ["The destination is required."];
        }

        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        if (!TryUserId(context, out var userId))
        {
            return Results.Unauthorized();
        }

        var result = await jobs.CreateAsync(request!.AgentId!.Value, request.DestinationId!.Value, ToInput(request), userId, cancellationToken);
        if (result.Outcome != JobOutcome.Done)
        {
            return Refused(result);
        }

        // The response may carry the repository's password: no cache may keep it.
        context.Response.Headers.CacheControl = "no-store";
        var repository = result.NewRepository is { } created ? new CreatedRepositoryResponse(created.Id, created.Path, created.Password) : null;
        return Results.Created($"{Prefix}/{result.Job!.Id}", new CreateJobResponse(result.Job, repository));
    }

    private static async Task<IResult> UpdateAsync(Guid id, UpdateJobRequest? request, HttpContext context, IBackupJobs jobs, CancellationToken cancellationToken)
    {
        if (!TryUserId(context, out var userId))
        {
            return Results.Unauthorized();
        }

        var input = new JobInput(request?.Name, request?.Enabled ?? false, request?.Sources, request?.Excludes, request?.Bandwidth, request?.Schedule, request?.Retention, request?.Hooks, request?.Alerts, request?.DockerConsistency);
        var result = await jobs.UpdateAsync(id, input, userId, cancellationToken);
        return result.Outcome == JobOutcome.Done ? Results.Ok(result.Job) : Refused(result);
    }

    private static async Task<IResult> DeleteAsync(Guid id, HttpContext context, IBackupJobs jobs, CancellationToken cancellationToken)
    {
        if (!TryUserId(context, out var userId))
        {
            return Results.Unauthorized();
        }

        var outcome = await jobs.DeleteAsync(id, userId, cancellationToken);
        return outcome == JobOutcome.Done ? Results.NoContent() : Refused(JobResult.Of(outcome));
    }

    private static JobInput ToInput(CreateJobRequest request) =>
        new(request.Name, request.Enabled ?? true, request.Sources, request.Excludes, request.Bandwidth, request.Schedule, request.Retention, request.Hooks, request.Alerts, request.DockerConsistency);

    private static IResult Refused(JobResult result) => result.Outcome switch
    {
        JobOutcome.NotFound => Results.NotFound(),
        JobOutcome.Invalid => Results.ValidationProblem(new Dictionary<string, string[]>(result.Errors ?? new Dictionary<string, string[]>())),
        JobOutcome.DuplicateName => Problem(StatusCodes.Status409Conflict, JobErrorCodes.NameTaken, "Another job of this agent has this name."),
        JobOutcome.AgentNotFound => Problem(StatusCodes.Status404NotFound, JobErrorCodes.AgentNotFound, "No such agent."),
        JobOutcome.AgentRevoked => Problem(StatusCodes.Status409Conflict, JobErrorCodes.AgentRevoked, "The agent is revoked."),
        JobOutcome.DestinationNotFound => Problem(StatusCodes.Status404NotFound, JobErrorCodes.DestinationNotFound, "No such destination."),
        JobOutcome.DestinationNotConnected => Problem(StatusCodes.Status409Conflict, JobErrorCodes.DestinationNotConnected, "The destination has no token yet: authorize it first."),
        JobOutcome.SourceOutsideRoots => Results.Problem(
            statusCode: StatusCodes.Status400BadRequest,
            title: "A source is outside the roots declared by the agent.",
            extensions: new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["code"] = JobErrorCodes.SourceOutsideRoots,
                ["sources"] = result.Errors?.GetValueOrDefault("sources") ?? [],
            }),
        JobOutcome.HookUnknown => Results.Problem(
            statusCode: StatusCodes.Status400BadRequest,
            title: "A hook is not declared in the agent's agent.json.",
            extensions: new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["code"] = JobErrorCodes.HookUnknown,
                ["hooks"] = result.Errors?.GetValueOrDefault("hooks") ?? [],
            }),
        JobOutcome.DatabaseInstanceUnknown => Results.Problem(
            statusCode: StatusCodes.Status400BadRequest,
            title: "A database source names no instance of this agent.",
            extensions: new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["code"] = JobErrorCodes.DatabaseInstanceUnknown,
                ["instances"] = result.Errors?.GetValueOrDefault("sources") ?? [],
            }),
        JobOutcome.ComposeProjectUnknown => Results.Problem(
            statusCode: StatusCodes.Status400BadRequest,
            title: "A Compose project is not in the agent's last Docker discovery, has no folder, or its folder is outside the agent's roots.",
            extensions: new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["code"] = JobErrorCodes.ComposeProjectUnknown,
                ["projects"] = result.Errors?.GetValueOrDefault("projects") ?? [],
            }),
        _ => Results.BadRequest(),
    };

    private static IResult Problem(int status, string code, string title) =>
        Results.Problem(statusCode: status, title: title, extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = code });

    private static bool TryUserId(HttpContext context, out Guid userId) =>
        Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out userId);
}

/// <param name="Enabled">Defaults to true.</param>
internal sealed record CreateJobRequest(
    Guid? AgentId,
    Guid? DestinationId,
    string? Name,
    bool? Enabled,
    IReadOnlyList<JobSourceInput?>? Sources,
    IReadOnlyList<string?>? Excludes,
    BandwidthLimitInput? Bandwidth,
    JobScheduleInput? Schedule,
    RetentionInput? Retention,
    JobHooksInput? Hooks,
    JobAlertsInput? Alerts,
    DockerConsistencyInput? DockerConsistency);

/// <summary>
/// The agent and the destination of a job do not change (decision 04b). Like every field, an absent schedule or
/// retention replaces the current one: the job then runs only on demand, or keeps everything; absent hooks remove them.
/// </summary>
internal sealed record UpdateJobRequest(
    string? Name,
    bool? Enabled,
    IReadOnlyList<JobSourceInput?>? Sources,
    IReadOnlyList<string?>? Excludes,
    BandwidthLimitInput? Bandwidth,
    JobScheduleInput? Schedule,
    RetentionInput? Retention,
    JobHooksInput? Hooks,
    JobAlertsInput? Alerts,
    DockerConsistencyInput? DockerConsistency);

/// <param name="Password">The restic password, shown this once: the user keeps it outside the application.</param>
internal sealed record CreatedRepositoryResponse(Guid Id, string Path, string Password);

/// <param name="Repository">Set when this job created the repository of its agent on its destination.</param>
internal sealed record CreateJobResponse(BackupJobDto Job, CreatedRepositoryResponse? Repository);

internal static class JobErrorCodes
{
    public const string NameTaken = "name_taken";
    public const string AgentNotFound = "agent_not_found";
    public const string AgentRevoked = "agent_revoked";
    public const string DestinationNotFound = "destination_not_found";
    public const string DestinationNotConnected = "destination_not_connected";
    public const string SourceOutsideRoots = "source_outside_roots";
    public const string HookUnknown = "hook_unknown";
    public const string DatabaseInstanceUnknown = "database_instance_unknown";
    public const string ComposeProjectUnknown = "compose_project_unknown";
}
