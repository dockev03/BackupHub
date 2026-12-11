using System.Security.Claims;
using BackupHub.Application.Agents;
using BackupHub.Application.Audit;
using BackupHub.Application.Restores;
using BackupHub.Application.Tenants;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Restores;
using BackupHub.Infrastructure.Identity;
using BackupHub.Server.Agents;
using BackupHub.Server.Auth;
using Microsoft.AspNetCore.Identity;

namespace BackupHub.Server.Restores;

/// <summary>
/// File restores (07a-2, F21, F25; PROTOCOL.md, "Restauration de fichiers"):
/// <c>POST /api/v1/jobs/{id}/snapshots/{snapshotId}/restore</c> sends <c>RestoreFiles</c> to the target agent, the
/// job's own by default, which writes into a new folder of its local <c>restoreDirectory</c>: never in place. Restoring
/// on another agent sends it the secrets of the source repository for this restore only, so the administrator gives a
/// TOTP code again (wrong codes count towards the lockout, S1). Every request is audited, accepted or not (S7).
/// Reading is open to every signed-in user; another tenant's job, agent or restore is not found (S19).
/// </summary>
internal static class FileRestoreEndpoints
{
    private const string Prefix = "/api/v1/file-restores";

    public static IEndpointRouteBuilder MapFileRestoreEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/v1/jobs/{id:guid}/snapshots/{snapshotId}/restore", RestoreAsync)
            .RequireAuthorization(AuthSetup.AdminPolicy).RequireRateLimiting(AuthSetup.RateLimitPolicy);
        var group = endpoints.MapGroup(Prefix);
        group.MapGet(string.Empty, ListAsync).RequireAuthorization(AuthSetup.ReaderPolicy);
        group.MapGet("/{restoreId:guid}", GetAsync).RequireAuthorization(AuthSetup.ReaderPolicy);
        group.MapPost("/{restoreId:guid}/cancel", CancelAsync).RequireAuthorization(AuthSetup.AdminPolicy);
        return endpoints;
    }

    /// <summary>Latest first; <c>limit</c> 1 to 200 (50 by default), optionally of one job and/or one agent (source or target).</summary>
    private static async Task<IResult> ListAsync(Guid? jobId, Guid? agentId, int? limit, IFileRestores restores, CancellationToken cancellationToken)
    {
        var size = limit ?? 50;
        if (size is < 1 or > 200)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["limit"] = ["Between 1 and 200."] });
        }

        return Results.Ok((await restores.ListAsync(jobId, agentId, size, cancellationToken)).Select(ToResponse));
    }

    private static async Task<IResult> GetAsync(Guid restoreId, IFileRestores restores, CancellationToken cancellationToken) =>
        await restores.GetAsync(restoreId, cancellationToken) is { } restore ? Results.Ok(ToResponse(restore)) : Results.NotFound();

    /// <summary>202 with the restore once the target agent took it: it goes on on the agent and reports by events.</summary>
    private static async Task<IResult> RestoreAsync(
        Guid id,
        string snapshotId,
        RestoreFilesApiRequest? request,
        HttpContext context,
        UserManager<ApplicationUser> userManager,
        Application.Jobs.IBackupJobs jobs,
        IFileRestores restores,
        IAgentCommands commands,
        ITenantContext tenant,
        IAuditLog audit,
        CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        var user = await userManager.GetUserAsync(context.User);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        if (await jobs.GetAsync(id, cancellationToken) is not { } job)
        {
            return Results.NotFound();
        }

        var input = new FileRestoreInput(request?.Paths, request?.TargetAgentId);
        var crossAgent = request?.TargetAgentId is { } target && target != job.AgentId;
        if (crossAgent)
        {
            // Another agent receives the secrets of this repository: the administrator proves it is them again (F25).
            var code = request?.Code?.Replace(" ", string.Empty, StringComparison.Ordinal).Replace("-", string.Empty, StringComparison.Ordinal);
            if (string.IsNullOrEmpty(code) || code.Length > 16)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["code"] = ["The authenticator code is required to restore on another agent."] });
            }

            if (await userManager.IsLockedOutAsync(user))
            {
                await AuditRefusalAsync(audit, user.Id, id, job.AgentId, snapshotId, input, "locked_out");
                return Problem(StatusCodes.Status403Forbidden, "locked_out", "The account is locked: try again later.");
            }

            var valid = user.TwoFactorEnabled
                && await userManager.VerifyTwoFactorTokenAsync(user, userManager.Options.Tokens.AuthenticatorTokenProvider, code);
            if (!valid)
            {
                // Counted like a failed sign-in: guessing codes here locks the account as the login page would (S1).
                await userManager.AccessFailedAsync(user);
                await AuditRefusalAsync(audit, user.Id, id, job.AgentId, snapshotId, input, "invalid_code");
                return Problem(StatusCodes.Status400BadRequest, "invalid_code", "Invalid code.");
            }

            await userManager.ResetAccessFailedCountAsync(user);
        }

        var prepared = await restores.PrepareAsync(id, snapshotId, input, user.Id, cancellationToken);
        if (prepared.Outcome != FileRestoreOutcome.Prepared)
        {
            if (prepared.Outcome != FileRestoreOutcome.NotFound)
            {
                await AuditRefusalAsync(audit, user.Id, id, job.AgentId, snapshotId, input, Code(prepared.Outcome));
            }

            return Refused(prepared);
        }

        var restore = prepared.Restore!;
        var result = await commands.RestoreFilesAsync(tenant.TenantId, restore.TargetAgentId, prepared.Request!, cancellationToken);
        var accepted = result.Reply is { Status: AgentReplyStatus.Ok } reply && reply.RunId == restore.Id;
        var outcome = result.Reply is { } answered ? answered.Status.ToString() : result.Failure.ToString();
        if (!accepted)
        {
            var reason = result.Reply is { Message.Length: > 0 } refusal
                ? $"The agent did not take the restore ({outcome}): {refusal.Message}"
                : $"The agent did not take the restore ({outcome}).";
            await restores.MarkNotStartedAsync(restore.Id, reason, CancellationToken.None);
        }

        await audit.WriteAsync(
            new AuditEvent(AuditAction.FileRestoreRequested, accepted)
            {
                UserId = user.Id,
                AgentId = restore.TargetAgentId,
                Target = restore.SnapshotId,
                Details = Details(restore.Id, restore.JobId, restore.SourceAgentId, restore.SnapshotId, restore.TargetAgentId, restore.Paths.Count, ("result", outcome)),
            },
            CancellationToken.None);

        if (accepted)
        {
            return Results.Accepted($"{Prefix}/{restore.Id}", ToResponse(restore with { Status = FileRestoreStatus.Pending }));
        }

        return result.Reply?.Status switch
        {
            AgentReplyStatus.Busy => Problem(StatusCodes.Status409Conflict, "run_in_progress", "The agent is already running a backup or a restore."),
            AgentReplyStatus.Disabled => Problem(StatusCodes.Status409Conflict, "restore_disabled", "Restores are disabled on this agent: restoreDirectory is not set in its agent.json."),
            AgentReplyStatus.Unsupported => Problem(StatusCodes.Status409Conflict, "agent_too_old", "The agent cannot restore files: update it."),
            null => result.Failure switch
            {
                AgentCommandFailure.Offline or AgentCommandFailure.Disconnected => Problem(StatusCodes.Status409Conflict, BrowseErrorCodes.AgentOffline, "The agent is offline."),
                AgentCommandFailure.TimedOut => Problem(StatusCodes.Status504GatewayTimeout, BrowseErrorCodes.AgentTimeout, "The agent did not answer in time."),
                _ => Problem(StatusCodes.Status502BadGateway, BrowseErrorCodes.AgentError, "The agent's answer could not be used."),
            },
            _ => Results.Problem(
                statusCode: StatusCodes.Status502BadGateway,
                title: "The agent refused the request.",
                extensions: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["code"] = BrowseErrorCodes.AgentError,
                    ["message"] = result.Reply!.Message.Length == 0 ? null : result.Reply.Message,
                }),
        };
    }

    /// <summary>202 once the target agent acknowledged: the restore ends with a <c>CANCELLED</c> event; what was written stays.</summary>
    private static async Task<IResult> CancelAsync(
        Guid restoreId,
        HttpContext context,
        IFileRestores restores,
        IAgentCommands commands,
        ITenantContext tenant,
        IAuditLog audit,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
        {
            return Results.Unauthorized();
        }

        if (await restores.GetAsync(restoreId, cancellationToken) is not { } restore)
        {
            return Results.NotFound();
        }

        if (restore.Status is not (FileRestoreStatus.Pending or FileRestoreStatus.Running))
        {
            return Problem(StatusCodes.Status409Conflict, "restore_not_running", "The restore is not running.");
        }

        var result = await commands.CancelRunAsync(tenant.TenantId, restore.TargetAgentId, new CancelRunRequest(restore.Id), cancellationToken);
        var acknowledged = result.Reply is { Status: AgentReplyStatus.Ok, Acknowledged: true };
        var outcome = result.Reply is { } answered ? answered.Status.ToString() : result.Failure.ToString();
        if (result.Failure is not AgentCommandFailure.Offline)
        {
            await audit.WriteAsync(
                new AuditEvent(AuditAction.FileRestoreCancelRequested, acknowledged)
                {
                    UserId = userId,
                    AgentId = restore.TargetAgentId,
                    Target = restore.SnapshotId,
                    Details = new Dictionary<string, string>(StringComparer.Ordinal) { ["restoreId"] = restore.Id.ToString(), ["result"] = outcome },
                },
                CancellationToken.None);
        }

        if (acknowledged)
        {
            return Results.Accepted($"{Prefix}/{restore.Id}");
        }

        return result.Reply?.Status switch
        {
            // The agent runs something else, or nothing: the restore ended meanwhile, its last event is on its way.
            AgentReplyStatus.NotFound => Problem(StatusCodes.Status409Conflict, "restore_not_running", "The agent is not running this restore."),
            null => result.Failure switch
            {
                AgentCommandFailure.Offline or AgentCommandFailure.Disconnected => Problem(StatusCodes.Status409Conflict, BrowseErrorCodes.AgentOffline, "The agent is offline."),
                AgentCommandFailure.TimedOut => Problem(StatusCodes.Status504GatewayTimeout, BrowseErrorCodes.AgentTimeout, "The agent did not answer in time."),
                _ => Problem(StatusCodes.Status502BadGateway, BrowseErrorCodes.AgentError, "The agent's answer could not be used."),
            },
            _ => Problem(StatusCodes.Status502BadGateway, BrowseErrorCodes.AgentError, "The agent refused the request."),
        };
    }

    private static IResult Refused(FileRestorePreparation prepared) => prepared.Outcome switch
    {
        FileRestoreOutcome.NotFound => Results.NotFound(),
        FileRestoreOutcome.Invalid => Results.ValidationProblem(new Dictionary<string, string[]>(prepared.Errors ?? new Dictionary<string, string[]>())),
        FileRestoreOutcome.TargetNotFound => Problem(StatusCodes.Status404NotFound, Code(prepared.Outcome), "No such target agent."),
        FileRestoreOutcome.TargetRevoked => Problem(StatusCodes.Status409Conflict, Code(prepared.Outcome), "The target agent is revoked."),
        _ => Results.BadRequest(),
    };

    private static string Code(FileRestoreOutcome outcome) => outcome switch
    {
        FileRestoreOutcome.Invalid => "invalid",
        FileRestoreOutcome.TargetNotFound => "restore_target_not_found",
        FileRestoreOutcome.TargetRevoked => "agent_revoked",
        _ => "refused",
    };

    private static Task AuditRefusalAsync(IAuditLog audit, Guid userId, Guid jobId, Guid sourceAgentId, string snapshotId, FileRestoreInput input, string reason) =>
        audit.WriteAsync(
            new AuditEvent(AuditAction.FileRestoreRequested, false)
            {
                UserId = userId,
                AgentId = input.TargetAgentId ?? sourceAgentId,
                Target = Cut(snapshotId),
                Details = Details(null, jobId, sourceAgentId, snapshotId, input.TargetAgentId ?? sourceAgentId, input.Paths?.Count ?? 0, ("reason", reason)),
            },
            CancellationToken.None);

    /// <summary>Only ids, counts and a cut snapshot id: never a code, a path or a secret.</summary>
    private static Dictionary<string, string> Details(
        Guid? restoreId, Guid jobId, Guid sourceAgentId, string snapshotId, Guid targetAgentId, int pathCount, (string Key, string Value) outcome)
    {
        var details = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["jobId"] = jobId.ToString(),
            ["snapshot"] = Cut(snapshotId),
            ["sourceAgentId"] = sourceAgentId.ToString(),
            ["targetAgentId"] = targetAgentId.ToString(),
            ["crossAgent"] = sourceAgentId != targetAgentId ? "true" : "false",
            ["pathCount"] = pathCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
            [outcome.Key] = outcome.Value,
        };
        if (restoreId is { } restore)
        {
            details["restoreId"] = restore.ToString();
        }

        return details;
    }

    private static string Cut(string? value) =>
        string.IsNullOrEmpty(value) ? string.Empty : value.Length <= FileRestore.SnapshotMaxLength ? value : value[..FileRestore.SnapshotMaxLength];

    private static FileRestoreResponse ToResponse(FileRestoreDto restore) => new(
        restore.Id,
        restore.JobId,
        restore.SourceAgentId,
        restore.TargetAgentId,
        restore.CrossAgent,
        restore.SnapshotId,
        restore.Paths,
        char.ToLowerInvariant(restore.Status.ToString()[0]) + restore.Status.ToString()[1..],
        restore.RequestedAt,
        restore.StartedAt,
        restore.FinishedAt,
        restore.RestoreDirectory,
        restore.EntriesRestored,
        restore.BytesRestored,
        restore.DurationMs,
        restore.Message);

    private static IResult Problem(int status, string code, string title) =>
        Results.Problem(statusCode: status, title: title, extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = code });
}

/// <param name="Paths">Paths of the snapshot to restore; absent or empty: the whole snapshot.</param>
/// <param name="TargetAgentId">Absent: the job's agent. Another agent of the tenant needs <c>Code</c>.</param>
/// <param name="Code">With another agent: the current code of the user's authenticator app (TOTP).</param>
internal sealed record RestoreFilesApiRequest(IReadOnlyList<string>? Paths, Guid? TargetAgentId, string? Code)
{
    public override string ToString() => $"RestoreFilesApiRequest {{ Paths = {Paths?.Count ?? 0}, TargetAgentId = {TargetAgentId}, Code = *** }}";
}

/// <param name="Status"><c>pending</c>, <c>running</c>, <c>succeeded</c>, <c>failed</c>, <c>cancelled</c> or <c>lost</c>.</param>
/// <param name="RestoreDirectory">The folder the target agent restores into, under its restoreDirectory, once it reported it.</param>
/// <param name="EntriesRestored">Files and folders written, on success.</param>
internal sealed record FileRestoreResponse(
    Guid Id,
    Guid JobId,
    Guid SourceAgentId,
    Guid TargetAgentId,
    bool CrossAgent,
    string SnapshotId,
    IReadOnlyList<string> Paths,
    string Status,
    DateTimeOffset RequestedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt,
    string? RestoreDirectory,
    long? EntriesRestored,
    long? BytesRestored,
    long? DurationMs,
    string? Message);
