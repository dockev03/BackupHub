using System.Security.Claims;
using BackupHub.Application.Agents;
using BackupHub.Application.Audit;
using BackupHub.Application.Databases;
using BackupHub.Application.Jobs;
using BackupHub.Application.Maintenance;
using BackupHub.Application.Tenants;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Jobs;
using BackupHub.Server.Agents;
using BackupHub.Server.Auth;

namespace BackupHub.Server.Jobs;

/// <summary>
/// Manual runs: <c>POST /api/v1/jobs/{id}/run</c> sends <c>RunJobNow</c> to the job's agent, <c>POST
/// /api/v1/runs/{id}/cancel</c> sends <c>CancelRun</c>. For administrators; another tenant's job or run is not found
/// (S19). Every request that reached the agent's stream is audited. The request carries the job's definition, never a
/// secret (S5): the agent asks for them with <c>GetJobSecrets</c>.
/// </summary>
internal static class RunEndpoints
{
    public static IEndpointRouteBuilder MapRunEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/runs", ListAsync).RequireAuthorization(AuthSetup.ReaderPolicy);
        endpoints.MapGet("/api/v1/runs/{id:guid}", GetAsync).RequireAuthorization(AuthSetup.ReaderPolicy);
        endpoints.MapPost("/api/v1/jobs/{id:guid}/run", RunAsync).RequireAuthorization(AuthSetup.AdminPolicy);
        endpoints.MapPost("/api/v1/runs/{id:guid}/cancel", CancelAsync).RequireAuthorization(AuthSetup.AdminPolicy);
        return endpoints;
    }

    /// <summary>
    /// The runs of the tenant, latest first, optionally of one job and/or one agent. Pages of <c>pageSize</c> (50 by
    /// default, 1 to 200); <c>nextPageToken</c> is handed back as <c>pageToken</c> for the next page.
    /// </summary>
    private static async Task<IResult> ListAsync(
        Guid? jobId,
        Guid? agentId,
        int? pageSize,
        string? pageToken,
        IJobRuns runs,
        CancellationToken cancellationToken)
    {
        var size = pageSize ?? RunPaging.DefaultPageSize;
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (size is < 1 or > RunPaging.MaxPageSize)
        {
            errors["pageSize"] = [$"Between 1 and {RunPaging.MaxPageSize}."];
        }

        RunPageCursor? after = null;
        if (pageToken is not null && !RunPageCursor.TryParse(pageToken, out after))
        {
            errors["pageToken"] = ["Not a token this server issued."];
        }

        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        return Results.Ok(await runs.ListAsync(jobId, agentId, size, after, cancellationToken));
    }

    private static async Task<IResult> GetAsync(Guid id, IJobRuns runs, CancellationToken cancellationToken) =>
        await runs.GetAsync(id, cancellationToken) is { } run ? Results.Ok(run) : Results.NotFound();

    /// <summary>
    /// 202 with the run id once the agent accepted the run: it goes on on the agent and reports by events. The run is
    /// recorded at once, so it exists even if its <c>STARTED</c> event is lost.
    /// </summary>
    private static async Task<IResult> RunAsync(
        Guid id,
        HttpContext context,
        IBackupJobs jobs,
        IJobRuns runs,
        IRunLiveEvents liveEvents,
        TimeProvider timeProvider,
        IAgentCommands commands,
        ITenantContext tenant,
        IAuditLog audit,
        IDatabaseInstances databases,
        IMaintenance maintenance,
        CancellationToken cancellationToken)
    {
        if (!TryUserId(context, out var userId))
        {
            return Results.Unauthorized();
        }

        if (await jobs.GetAsync(id, cancellationToken) is not { } job)
        {
            return Results.NotFound();
        }

        if (!job.Enabled)
        {
            return Problem(StatusCodes.Status409Conflict, RunErrorCodes.JobDisabled, "The job is disabled.");
        }

        // A database source carries its instance's parameters (06a-3); a path-only job needs none.
        var instances = job.Sources.Any(s => s.InstanceId is not null) ? await databases.ListAsync(job.AgentId, cancellationToken) : [];
        // Every retention keeps the snapshots younger than the tenant's minimum (07b, S15).
        var request = new RunJobNowRequest(job, instances) { MinimumRetentionDays = await maintenance.MinimumRetentionDaysAsync(cancellationToken) };
        var result = await commands.RunJobNowAsync(tenant.TenantId, job.AgentId, request, cancellationToken);
        var runId = result.Reply?.Status == AgentReplyStatus.Ok ? result.Reply.RunId : null;
        if (runId is { } accepted)
        {
            await runs.RecordAcceptedAsync(job.AgentId, job.Id, accepted, cancellationToken);
            liveEvents.Publish(new RunLiveEvent(tenant.TenantId, accepted, job.Id, job.AgentId, RunLiveKind.Started, RunStatus.Running, timeProvider.GetUtcNow(), null));
        }

        if (result.Failure is not AgentCommandFailure.Offline)
        {
            var details = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["jobId"] = job.Id.ToString(),
                ["result"] = Outcome(result),
            };
            if (runId is { } started)
            {
                details["runId"] = started.ToString();
            }

            await audit.WriteAsync(
                new AuditEvent(AuditAction.RunStarted, runId is not null) { UserId = userId, AgentId = job.AgentId, Target = job.Name, Details = details },
                CancellationToken.None);
        }

        if (runId is { } runIdValue)
        {
            return Results.Accepted($"/api/v1/runs/{runIdValue}", new RunStartedResponse(runIdValue));
        }

        return result.Reply?.Status switch
        {
            AgentReplyStatus.Busy => Problem(StatusCodes.Status409Conflict, RunErrorCodes.RunInProgress, "The agent is already running a backup."),
            AgentReplyStatus.Disabled => Problem(StatusCodes.Status409Conflict, RunErrorCodes.JobDisabled, "The job is disabled."),
            _ => Unanswered(context, result),
        };
    }

    /// <summary>202 once the agent acknowledged: the run ends with a <c>CANCELLED</c> event.</summary>
    private static async Task<IResult> CancelAsync(
        Guid id,
        HttpContext context,
        IJobRuns runs,
        IAgentCommands commands,
        ITenantContext tenant,
        IAuditLog audit,
        CancellationToken cancellationToken)
    {
        if (!TryUserId(context, out var userId))
        {
            return Results.Unauthorized();
        }

        if (await runs.GetAsync(id, cancellationToken) is not { } run)
        {
            return Results.NotFound();
        }

        if (run.Status != RunStatus.Running)
        {
            return Problem(StatusCodes.Status409Conflict, RunErrorCodes.RunNotRunning, "The run is not running.");
        }

        var result = await commands.CancelRunAsync(tenant.TenantId, run.AgentId, new CancelRunRequest(run.Id), cancellationToken);
        var acknowledged = result.Reply is { Status: AgentReplyStatus.Ok, Acknowledged: true };
        if (result.Failure is not AgentCommandFailure.Offline)
        {
            await audit.WriteAsync(
                new AuditEvent(AuditAction.RunCancelRequested, acknowledged)
                {
                    UserId = userId,
                    AgentId = run.AgentId,
                    Target = run.Id.ToString(),
                    Details = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["runId"] = run.Id.ToString(),
                        ["jobId"] = run.JobId.ToString(),
                        ["result"] = Outcome(result),
                    },
                },
                CancellationToken.None);
        }

        if (acknowledged)
        {
            return Results.Accepted();
        }

        return result.Reply?.Status == AgentReplyStatus.NotFound
            // The agent runs another run, or none: this one ended meanwhile, its last event is on its way.
            ? Problem(StatusCodes.Status409Conflict, RunErrorCodes.RunNotRunning, "The agent is not running this run.")
            : Unanswered(context, result);
    }

    private static string Outcome(AgentCommandResult result) =>
        result.Reply is { } reply ? reply.Status.ToString() : result.Failure.ToString();

    /// <summary>No usable answer: the same codes as the other requests sent to an agent.</summary>
    private static IResult Unanswered(HttpContext context, AgentCommandResult result)
    {
        if (result.Reply is null)
        {
            return result.Failure switch
            {
                AgentCommandFailure.Offline or AgentCommandFailure.Disconnected => Problem(StatusCodes.Status409Conflict, BrowseErrorCodes.AgentOffline, "The agent is offline."),
                AgentCommandFailure.TimedOut => Problem(StatusCodes.Status504GatewayTimeout, BrowseErrorCodes.AgentTimeout, "The agent did not answer in time."),
                AgentCommandFailure.QueueFull => Busy(context),
                _ => Problem(StatusCodes.Status502BadGateway, BrowseErrorCodes.AgentError, "The agent's answer could not be used."),
            };
        }

        // Refused by the agent (invalid request, protocol too old...): its text helps, it carries no secret.
        var message = result.Reply.Message;
        return Results.Problem(
            statusCode: StatusCodes.Status502BadGateway,
            title: "The agent refused the request.",
            extensions: new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["code"] = BrowseErrorCodes.AgentError,
                ["message"] = message.Length == 0 ? null : message,
            });
    }

    private static IResult Busy(HttpContext context)
    {
        context.Response.Headers.RetryAfter = "1";
        return Problem(StatusCodes.Status503ServiceUnavailable, BrowseErrorCodes.AgentBusy, "The agent is busy, try again.");
    }

    private static IResult Problem(int status, string code, string title) =>
        Results.Problem(statusCode: status, title: title, extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = code });

    private static bool TryUserId(HttpContext context, out Guid userId) =>
        Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out userId);
}

internal sealed record RunStartedResponse(Guid RunId);

internal static class RunPaging
{
    public const int DefaultPageSize = 50;
    public const int MaxPageSize = 200;
}

internal static class RunErrorCodes
{
    public const string JobDisabled = "job_disabled";
    public const string RunInProgress = "run_in_progress";
    public const string RunNotRunning = "run_not_running";
}
