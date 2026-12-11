using System.Security.Claims;
using BackupHub.Application.Agents;
using BackupHub.Application.Audit;
using BackupHub.Application.Databases;
using BackupHub.Application.Tenants;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Databases;
using BackupHub.Infrastructure.Identity;
using BackupHub.Server.Agents;
using BackupHub.Server.Auth;
using Microsoft.AspNetCore.Identity;

namespace BackupHub.Server.Databases;

/// <summary>
/// Database restores (06b, F22, docs/DATABASES.md): <c>POST /api/v1/databases/{id}/restore</c> sends
/// <c>RestoreDatabase</c> to the instance's agent, from the snapshot of a job that backs up this database, into a new
/// database by default (<c>&lt;base&gt;_restore_&lt;AAAAMMJJ&gt;</c>) of the same instance or of another instance of the
/// same agent and engine. Over an existing database, the administrator types its name and gives a TOTP code again
/// (wrong codes count towards the lockout, S1). Every request is audited, accepted or not (S7, S9). Reading is open to
/// every signed-in user; another tenant's instance or restore is not found (S19).
/// </summary>
internal static class DatabaseRestoreEndpoints
{
    private const string Prefix = "/api/v1/databases";

    public static IEndpointRouteBuilder MapDatabaseRestoreEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup(Prefix);
        group.MapGet("/restores", ListAsync).RequireAuthorization(AuthSetup.ReaderPolicy);
        group.MapGet("/restores/{restoreId:guid}", GetAsync).RequireAuthorization(AuthSetup.ReaderPolicy);
        group.MapPost("/restores/{restoreId:guid}/cancel", CancelAsync).RequireAuthorization(AuthSetup.AdminPolicy);
        group.MapPost("/{id:guid}/restore", RestoreAsync).RequireAuthorization(AuthSetup.AdminPolicy).RequireRateLimiting(AuthSetup.RateLimitPolicy);
        return endpoints;
    }

    /// <summary>Latest first; <c>limit</c> 1 to 200 (50 by default), optionally of one instance (source or target).</summary>
    private static async Task<IResult> ListAsync(Guid? instanceId, int? limit, IDatabaseRestores restores, CancellationToken cancellationToken)
    {
        var size = limit ?? 50;
        if (size is < 1 or > 200)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["limit"] = ["Between 1 and 200."] });
        }

        return Results.Ok((await restores.ListAsync(instanceId, size, cancellationToken)).Select(ToResponse));
    }

    private static async Task<IResult> GetAsync(Guid restoreId, IDatabaseRestores restores, CancellationToken cancellationToken) =>
        await restores.GetAsync(restoreId, cancellationToken) is { } restore ? Results.Ok(ToResponse(restore)) : Results.NotFound();

    /// <summary>202 with the restore once the agent took it: it goes on on the agent and reports by events.</summary>
    private static async Task<IResult> RestoreAsync(
        Guid id,
        RestoreDatabaseApiRequest? request,
        HttpContext context,
        UserManager<ApplicationUser> userManager,
        IDatabaseRestores restores,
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

        var overwrite = request?.Overwrite ?? false;
        var input = new DatabaseRestoreInput(request?.JobId, request?.Database, request?.Snapshot, request?.TargetInstanceId, request?.TargetDatabase, overwrite);
        if (overwrite)
        {
            // The name is typed by the administrator: the default name is never overwritten blindly.
            var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
            if (string.IsNullOrEmpty(request?.TargetDatabase))
            {
                errors["targetDatabase"] = ["The database to overwrite is required."];
            }
            else if (!string.Equals(request.ConfirmDatabase, request.TargetDatabase, StringComparison.Ordinal))
            {
                errors["confirmDatabase"] = ["Type the name of the database to overwrite."];
            }

            var code = request?.Code?.Replace(" ", string.Empty, StringComparison.Ordinal).Replace("-", string.Empty, StringComparison.Ordinal);
            if (string.IsNullOrEmpty(code) || code.Length > 16)
            {
                errors["code"] = ["The authenticator code is required to overwrite a database."];
            }

            if (errors.Count > 0)
            {
                return Results.ValidationProblem(errors);
            }

            if (await userManager.IsLockedOutAsync(user))
            {
                await AuditRefusalAsync(audit, user.Id, id, input, "locked_out");
                return Problem(StatusCodes.Status403Forbidden, "locked_out", "The account is locked: try again later.");
            }

            var valid = user.TwoFactorEnabled
                && await userManager.VerifyTwoFactorTokenAsync(user, userManager.Options.Tokens.AuthenticatorTokenProvider, code!);
            if (!valid)
            {
                // Counted like a failed sign-in: guessing codes here locks the account as the login page would (S1).
                await userManager.AccessFailedAsync(user);
                await AuditRefusalAsync(audit, user.Id, id, input, "invalid_code");
                return Problem(StatusCodes.Status400BadRequest, "invalid_code", "Invalid code.");
            }

            await userManager.ResetAccessFailedCountAsync(user);
        }

        var prepared = await restores.PrepareAsync(id, input, user.Id, cancellationToken);
        if (prepared.Outcome != DatabaseRestoreOutcome.Prepared)
        {
            if (prepared.Outcome != DatabaseRestoreOutcome.NotFound)
            {
                await AuditRefusalAsync(audit, user.Id, id, input, Code(prepared.Outcome));
            }

            return Refused(prepared);
        }

        var restore = prepared.Restore!;
        var result = await commands.RestoreDatabaseAsync(tenant.TenantId, restore.AgentId, prepared.Request!, cancellationToken);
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
            new AuditEvent(AuditAction.DatabaseRestoreRequested, accepted)
            {
                UserId = user.Id,
                AgentId = restore.AgentId,
                Target = restore.TargetDatabase,
                Details = Details(restore.Id, id, input with { Snapshot = restore.Snapshot, TargetDatabase = restore.TargetDatabase, TargetInstanceId = restore.TargetInstanceId }, ("result", outcome)),
            },
            CancellationToken.None);

        if (accepted)
        {
            return Results.Accepted($"{Prefix}/restores/{restore.Id}", ToResponse(restore with { Status = DatabaseRestoreStatus.Pending }));
        }

        return result.Reply?.Status switch
        {
            AgentReplyStatus.Busy => Problem(StatusCodes.Status409Conflict, "run_in_progress", "The agent is already running a backup or a restore."),
            AgentReplyStatus.Unsupported => Problem(StatusCodes.Status409Conflict, "agent_too_old", "The agent cannot restore databases: update it."),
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

    /// <summary>
    /// 202 once the agent acknowledged: the restore ends with a <c>CANCELLED</c> event. The agent takes the restore's id
    /// for a run's (it holds one slot for both).
    /// </summary>
    private static async Task<IResult> CancelAsync(
        Guid restoreId,
        HttpContext context,
        IDatabaseRestores restores,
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

        if (restore.Status is not (DatabaseRestoreStatus.Pending or DatabaseRestoreStatus.Running))
        {
            return Problem(StatusCodes.Status409Conflict, "restore_not_running", "The restore is not running.");
        }

        var result = await commands.CancelRunAsync(tenant.TenantId, restore.AgentId, new CancelRunRequest(restore.Id), cancellationToken);
        var acknowledged = result.Reply is { Status: AgentReplyStatus.Ok, Acknowledged: true };
        var outcome = result.Reply is { } answered ? answered.Status.ToString() : result.Failure.ToString();
        if (result.Failure is not AgentCommandFailure.Offline)
        {
            await audit.WriteAsync(
                new AuditEvent(AuditAction.DatabaseRestoreCancelRequested, acknowledged)
                {
                    UserId = userId,
                    AgentId = restore.AgentId,
                    Target = restore.TargetDatabase,
                    Details = new Dictionary<string, string>(StringComparer.Ordinal) { ["restoreId"] = restore.Id.ToString(), ["result"] = outcome },
                },
                CancellationToken.None);
        }

        if (acknowledged)
        {
            return Results.Accepted($"{Prefix}/restores/{restore.Id}");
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

    private static IResult Refused(DatabaseRestorePreparation prepared) => prepared.Outcome switch
    {
        DatabaseRestoreOutcome.NotFound => Results.NotFound(),
        DatabaseRestoreOutcome.Invalid => Results.ValidationProblem(new Dictionary<string, string[]>(prepared.Errors ?? new Dictionary<string, string[]>())),
        DatabaseRestoreOutcome.NotBackedUp => Problem(StatusCodes.Status409Conflict, Code(prepared.Outcome), "This job does not back up this database of the instance."),
        DatabaseRestoreOutcome.TargetNotFound => Problem(StatusCodes.Status404NotFound, Code(prepared.Outcome), "No such target instance on the agent of the source."),
        DatabaseRestoreOutcome.EngineMismatch => Problem(StatusCodes.Status409Conflict, Code(prepared.Outcome), "The target instance runs another engine than the source."),
        DatabaseRestoreOutcome.EngineNotSupported => Problem(StatusCodes.Status409Conflict, Code(prepared.Outcome), "This engine is restored by hand (Redis, SQLite): see the documentation."),
        DatabaseRestoreOutcome.OverwriteRequired => Problem(StatusCodes.Status409Conflict, Code(prepared.Outcome), "Restoring over the source database needs the overwrite confirmation."),
        DatabaseRestoreOutcome.AgentRevoked => Problem(StatusCodes.Status409Conflict, Code(prepared.Outcome), "The agent is revoked."),
        _ => Results.BadRequest(),
    };

    private static string Code(DatabaseRestoreOutcome outcome) => outcome switch
    {
        DatabaseRestoreOutcome.Invalid => "invalid",
        DatabaseRestoreOutcome.NotBackedUp => "database_not_backed_up",
        DatabaseRestoreOutcome.TargetNotFound => "restore_target_not_found",
        DatabaseRestoreOutcome.EngineMismatch => "restore_engine_mismatch",
        DatabaseRestoreOutcome.EngineNotSupported => "restore_not_supported",
        DatabaseRestoreOutcome.OverwriteRequired => "overwrite_required",
        DatabaseRestoreOutcome.AgentRevoked => "agent_revoked",
        _ => "refused",
    };

    private static Task AuditRefusalAsync(IAuditLog audit, Guid userId, Guid sourceInstanceId, DatabaseRestoreInput input, string reason) =>
        audit.WriteAsync(
            new AuditEvent(AuditAction.DatabaseRestoreRequested, false)
            {
                UserId = userId,
                Target = input.TargetDatabase ?? input.Database,
                Details = Details(null, sourceInstanceId, input, ("reason", reason)),
            },
            CancellationToken.None);

    /// <summary>Only checked or bounded values: the texts the user sent are cut, never a code or a secret.</summary>
    private static Dictionary<string, string> Details(Guid? restoreId, Guid sourceInstanceId, DatabaseRestoreInput input, (string Key, string Value) outcome)
    {
        var details = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["sourceInstanceId"] = sourceInstanceId.ToString(),
            ["overwrite"] = input.Overwrite ? "true" : "false",
            [outcome.Key] = outcome.Value,
        };
        if (restoreId is { } restore)
        {
            details["restoreId"] = restore.ToString();
        }

        void Add(string key, string? value)
        {
            if (!string.IsNullOrEmpty(value))
            {
                details[key] = value.Length <= DatabaseNames.MaxDatabaseNameLength ? value : value[..DatabaseNames.MaxDatabaseNameLength];
            }
        }

        Add("database", input.Database);
        Add("snapshot", input.Snapshot);
        Add("targetDatabase", input.TargetDatabase);
        Add("jobId", input.JobId?.ToString());
        Add("targetInstanceId", input.TargetInstanceId?.ToString());
        return details;
    }

    private static DatabaseRestoreResponse ToResponse(DatabaseRestoreDto restore) => new(
        restore.Id,
        restore.AgentId,
        restore.JobId,
        restore.SourceInstanceId,
        restore.Database,
        restore.Snapshot,
        restore.TargetInstanceId,
        restore.TargetDatabase,
        restore.Overwrite,
        char.ToLowerInvariant(restore.Status.ToString()[0]) + restore.Status.ToString()[1..],
        restore.RequestedAt,
        restore.StartedAt,
        restore.FinishedAt,
        restore.BytesRestored,
        restore.DurationMs,
        restore.Message);

    private static IResult Problem(int status, string code, string title) =>
        Results.Problem(statusCode: status, title: title, extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = code });
}

/// <param name="JobId">The job whose repository holds the snapshot; it must back up this database of the instance.</param>
/// <param name="Snapshot">Absent: <c>latest</c>; otherwise a snapshot id.</param>
/// <param name="TargetInstanceId">Absent: the source instance.</param>
/// <param name="TargetDatabase">Absent: <c>&lt;base&gt;_restore_&lt;AAAAMMJJ&gt;</c>; required to overwrite.</param>
/// <param name="ConfirmDatabase">With <c>Overwrite</c>: the target name typed again.</param>
/// <param name="Code">With <c>Overwrite</c>: the current code of the user's authenticator app (TOTP).</param>
internal sealed record RestoreDatabaseApiRequest(
    Guid? JobId,
    string? Database,
    string? Snapshot,
    Guid? TargetInstanceId,
    string? TargetDatabase,
    bool? Overwrite,
    string? ConfirmDatabase,
    string? Code)
{
    public override string ToString() => $"RestoreDatabaseApiRequest {{ Database = {Database}, TargetDatabase = {TargetDatabase}, Code = *** }}";
}

/// <param name="Status"><c>pending</c>, <c>running</c>, <c>succeeded</c>, <c>failed</c>, <c>cancelled</c> or <c>lost</c>.</param>
internal sealed record DatabaseRestoreResponse(
    Guid Id,
    Guid AgentId,
    Guid JobId,
    Guid SourceInstanceId,
    string Database,
    string Snapshot,
    Guid TargetInstanceId,
    string TargetDatabase,
    bool Overwrite,
    string Status,
    DateTimeOffset RequestedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt,
    long? BytesRestored,
    long? DurationMs,
    string? Message);
