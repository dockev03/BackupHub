using System.Security.Claims;
using System.Text.Json;
using BackupHub.Application.Audit;
using BackupHub.Application.Maintenance;
using BackupHub.Domain.Audit;
using BackupHub.Infrastructure.Identity;
using BackupHub.Server.Agents;
using BackupHub.Server.Auth;
using Microsoft.AspNetCore.Identity;

namespace BackupHub.Server.Maintenance;

/// <summary>
/// Repository maintenance (07b; PROTOCOL.md, "Intégrité, test de restauration et suppression"): integrity checks of the
/// repositories (F20), restore tests of the jobs (F23), and the protected deletion of snapshots with its grace period
/// (F26, S15). Reading is open to every signed-in user; changes are the administrators'. Scheduling a deletion and
/// changing the protection ask for a TOTP code again (wrong codes count towards the lockout, S1). Every change is
/// audited (S7); another tenant's repository, job or operation is not found (S19).
/// </summary>
internal static class MaintenanceEndpoints
{
    /// <summary>The report file: the API's shape (camelCase, enums as names), indented to be read.</summary>
    private static readonly JsonSerializerOptions ReportJson = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    public static IEndpointRouteBuilder MapMaintenanceEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/repositories/integrity", ListIntegrityAsync).RequireAuthorization(AuthSetup.ReaderPolicy);
        endpoints.MapGet("/api/v1/repositories/{id:guid}/integrity", GetIntegrityAsync).RequireAuthorization(AuthSetup.ReaderPolicy);
        endpoints.MapPut("/api/v1/repositories/{id:guid}/integrity", SaveIntegrityAsync).RequireAuthorization(AuthSetup.AdminPolicy);
        endpoints.MapPost("/api/v1/repositories/{id:guid}/integrity/checks", StartCheckAsync)
            .RequireAuthorization(AuthSetup.AdminPolicy).RequireRateLimiting(AuthSetup.RateLimitPolicy);

        endpoints.MapGet("/api/v1/jobs/{id:guid}/restore-tests", GetRestoreTestsAsync).RequireAuthorization(AuthSetup.ReaderPolicy);
        endpoints.MapPut("/api/v1/jobs/{id:guid}/restore-tests/settings", SaveRestoreTestSettingsAsync).RequireAuthorization(AuthSetup.AdminPolicy);
        endpoints.MapPost("/api/v1/jobs/{id:guid}/restore-tests", StartRestoreTestAsync)
            .RequireAuthorization(AuthSetup.AdminPolicy).RequireRateLimiting(AuthSetup.RateLimitPolicy);
        endpoints.MapGet("/api/v1/restore-tests/{testId:guid}/report", ReportAsync).RequireAuthorization(AuthSetup.ReaderPolicy);

        endpoints.MapPost("/api/v1/maintenance/{operationId:guid}/cancel", CancelAsync).RequireAuthorization(AuthSetup.AdminPolicy);

        endpoints.MapGet("/api/v1/jobs/{id:guid}/deletion-requests", ListDeletionsAsync).RequireAuthorization(AuthSetup.ReaderPolicy);
        endpoints.MapPost("/api/v1/jobs/{id:guid}/deletion-requests", ScheduleDeletionAsync)
            .RequireAuthorization(AuthSetup.AdminPolicy).RequireRateLimiting(AuthSetup.RateLimitPolicy);
        endpoints.MapPost("/api/v1/deletion-requests/{deletionId:guid}/cancel", CancelDeletionAsync).RequireAuthorization(AuthSetup.AdminPolicy);

        endpoints.MapGet("/api/v1/settings/protection", GetProtectionAsync).RequireAuthorization(AuthSetup.ReaderPolicy);
        endpoints.MapPut("/api/v1/settings/protection", SaveProtectionAsync)
            .RequireAuthorization(AuthSetup.AdminPolicy).RequireRateLimiting(AuthSetup.RateLimitPolicy);
        return endpoints;
    }

    private static async Task<IResult> ListIntegrityAsync(IMaintenance maintenance, CancellationToken cancellationToken) =>
        Results.Ok(await maintenance.ListIntegrityAsync(cancellationToken));

    private static async Task<IResult> GetIntegrityAsync(Guid id, IMaintenance maintenance, CancellationToken cancellationToken) =>
        await maintenance.GetIntegrityAsync(id, cancellationToken) is { } integrity ? Results.Ok(integrity) : Results.NotFound();

    private static async Task<IResult> SaveIntegrityAsync(Guid id, IntegritySettingsInput? input, HttpContext context, IMaintenance maintenance, CancellationToken cancellationToken)
    {
        if (!TryUserId(context, out var userId))
        {
            return Results.Unauthorized();
        }

        var result = await maintenance.SaveIntegritySettingsAsync(id, input ?? new IntegritySettingsInput(null, null, null, null), userId, cancellationToken);
        return result.Outcome == MaintenanceOutcome.Started ? Results.Ok(result.Value) : Refused(result);
    }

    /// <summary>202 with the check once the agent took it: it goes on on the agent and reports by events.</summary>
    private static async Task<IResult> StartCheckAsync(Guid id, HttpContext context, IMaintenance maintenance, CancellationToken cancellationToken)
    {
        if (!TryUserId(context, out var userId))
        {
            return Results.Unauthorized();
        }

        var result = await maintenance.StartCheckAsync(id, userId, cancellationToken);
        return result.Outcome == MaintenanceOutcome.Started
            ? Results.Accepted($"/api/v1/repositories/{id}/integrity", result.Value)
            : Refused(result);
    }

    private static async Task<IResult> GetRestoreTestsAsync(Guid id, IMaintenance maintenance, CancellationToken cancellationToken) =>
        await maintenance.GetRestoreTestsAsync(id, cancellationToken) is { } tests ? Results.Ok(tests) : Results.NotFound();

    private static async Task<IResult> SaveRestoreTestSettingsAsync(Guid id, RestoreTestSettingsInput? input, HttpContext context, IMaintenance maintenance, CancellationToken cancellationToken)
    {
        if (!TryUserId(context, out var userId))
        {
            return Results.Unauthorized();
        }

        var result = await maintenance.SaveRestoreTestSettingsAsync(id, input ?? new RestoreTestSettingsInput(null, null, null), userId, cancellationToken);
        return result.Outcome == MaintenanceOutcome.Started ? Results.Ok(result.Value) : Refused(result);
    }

    private static async Task<IResult> StartRestoreTestAsync(Guid id, HttpContext context, IMaintenance maintenance, CancellationToken cancellationToken)
    {
        if (!TryUserId(context, out var userId))
        {
            return Results.Unauthorized();
        }

        var result = await maintenance.StartRestoreTestAsync(id, userId, cancellationToken);
        return result.Outcome == MaintenanceOutcome.Started
            ? Results.Accepted($"/api/v1/restore-tests/{result.Value!.Id}/report", result.Value)
            : Refused(result);
    }

    /// <summary>The test and its report as a JSON file to keep (F23): paths, sizes and results only, never content.</summary>
    private static async Task<IResult> ReportAsync(Guid testId, HttpContext context, IMaintenance maintenance, CancellationToken cancellationToken)
    {
        if (await maintenance.GetRestoreTestAsync(testId, cancellationToken) is not { } test)
        {
            return Results.NotFound();
        }

        context.Response.Headers.CacheControl = "no-store";
        var json = JsonSerializer.SerializeToUtf8Bytes(test, ReportJson);
        return Results.File(json, "application/json", $"restore-test-{test.Id:D}.json");
    }

    /// <summary>202 once the agent acknowledged: the operation ends with a <c>CANCELLED</c> event.</summary>
    private static async Task<IResult> CancelAsync(Guid operationId, HttpContext context, IMaintenance maintenance, CancellationToken cancellationToken)
    {
        if (!TryUserId(context, out var userId))
        {
            return Results.Unauthorized();
        }

        var result = await maintenance.CancelAsync(operationId, userId, cancellationToken);
        return result.Outcome == MaintenanceOutcome.Started ? Results.Accepted() : Refused(result);
    }

    private static async Task<IResult> ListDeletionsAsync(Guid id, Application.Jobs.IBackupJobs jobs, IMaintenance maintenance, CancellationToken cancellationToken)
    {
        if (await jobs.GetAsync(id, cancellationToken) is null)
        {
            return Results.NotFound();
        }

        return Results.Ok(await maintenance.ListDeletionsAsync(id, cancellationToken));
    }

    /// <summary>
    /// 202 with the deletion request, effective after the tenant's grace period: until then it can be cancelled and nothing
    /// is sent to the agent (F26). The job's agent lists the snapshots first: each must be this job's and older than the
    /// minimum age (S15).
    /// </summary>
    private static async Task<IResult> ScheduleDeletionAsync(
        Guid id,
        ScheduleDeletionApiRequest? request,
        HttpContext context,
        UserManager<ApplicationUser> userManager,
        IMaintenance maintenance,
        IAuditLog audit,
        CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        var user = await userManager.GetUserAsync(context.User);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        var refusal = await VerifyCodeAsync(userManager, user, request?.Code, reason =>
            audit.WriteAsync(
                new AuditEvent(AuditAction.SnapshotDeletionRequested, false)
                {
                    UserId = user.Id,
                    Target = id.ToString(),
                    Details = new Dictionary<string, string>(StringComparer.Ordinal) { ["jobId"] = id.ToString(), ["reason"] = reason },
                },
                CancellationToken.None));
        if (refusal is not null)
        {
            return refusal;
        }

        var result = await maintenance.ScheduleDeletionAsync(id, request?.SnapshotIds, user.Id, cancellationToken);
        return result.Outcome == MaintenanceOutcome.Started
            ? Results.Accepted($"/api/v1/jobs/{id}/deletion-requests", result.Value)
            : Refused(result);
    }

    private static async Task<IResult> CancelDeletionAsync(Guid deletionId, HttpContext context, IMaintenance maintenance, CancellationToken cancellationToken)
    {
        if (!TryUserId(context, out var userId))
        {
            return Results.Unauthorized();
        }

        var result = await maintenance.CancelDeletionAsync(deletionId, userId, cancellationToken);
        return result.Outcome == MaintenanceOutcome.Started ? Results.Ok(result.Value) : Refused(result);
    }

    private static async Task<IResult> GetProtectionAsync(IMaintenance maintenance, CancellationToken cancellationToken) =>
        Results.Ok(await maintenance.GetProtectionAsync(cancellationToken));

    /// <summary>Any change asks for a TOTP code; lowering a value below its default is the audited unlock of S15.</summary>
    private static async Task<IResult> SaveProtectionAsync(
        SaveProtectionApiRequest? request,
        HttpContext context,
        UserManager<ApplicationUser> userManager,
        IMaintenance maintenance,
        IAuditLog audit,
        CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        var user = await userManager.GetUserAsync(context.User);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        var refusal = await VerifyCodeAsync(userManager, user, request?.Code, reason =>
            audit.WriteAsync(
                new AuditEvent(AuditAction.ProtectionSettingsChanged, false)
                {
                    UserId = user.Id,
                    Details = new Dictionary<string, string>(StringComparer.Ordinal) { ["reason"] = reason },
                },
                CancellationToken.None));
        if (refusal is not null)
        {
            return refusal;
        }

        var result = await maintenance.SaveProtectionAsync(
            new ProtectionSettingsInput(request?.MinimumRetentionDays, request?.DeletionGraceHours), user.Id, cancellationToken);
        return result.Outcome == MaintenanceOutcome.Started ? Results.Ok(result.Value) : Refused(result);
    }

    /// <summary>Null when the code is right; otherwise the answer, after counting a wrong code like a failed sign-in (S1).</summary>
    private static async Task<IResult?> VerifyCodeAsync(UserManager<ApplicationUser> userManager, ApplicationUser user, string? rawCode, Func<string, Task> auditRefusal)
    {
        var code = rawCode?.Replace(" ", string.Empty, StringComparison.Ordinal).Replace("-", string.Empty, StringComparison.Ordinal);
        if (string.IsNullOrEmpty(code) || code.Length > 16)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["code"] = ["The authenticator code is required."] });
        }

        if (await userManager.IsLockedOutAsync(user))
        {
            await auditRefusal("locked_out");
            return Problem(StatusCodes.Status403Forbidden, "locked_out", "The account is locked: try again later.");
        }

        var valid = user.TwoFactorEnabled
            && await userManager.VerifyTwoFactorTokenAsync(user, userManager.Options.Tokens.AuthenticatorTokenProvider, code);
        if (!valid)
        {
            await userManager.AccessFailedAsync(user);
            await auditRefusal("invalid_code");
            return Problem(StatusCodes.Status400BadRequest, "invalid_code", "Invalid code.");
        }

        await userManager.ResetAccessFailedCountAsync(user);
        return null;
    }

    private static IResult Refused<T>(MaintenanceResult<T> result) => result.Outcome switch
    {
        MaintenanceOutcome.NotFound => Results.NotFound(),
        MaintenanceOutcome.Invalid => Results.ValidationProblem(new Dictionary<string, string[]>(result.Errors ?? new Dictionary<string, string[]>())),
        MaintenanceOutcome.NotInitialized => Problem(StatusCodes.Status409Conflict, "repository_not_initialized", "No run created the repository yet."),
        MaintenanceOutcome.NoJob => Problem(StatusCodes.Status409Conflict, "repository_without_job", "The repository has no job left."),
        MaintenanceOutcome.AlreadyActive => Problem(StatusCodes.Status409Conflict, "operation_in_progress", "An operation of this kind is already waiting or running."),
        MaintenanceOutcome.AgentOffline => Problem(StatusCodes.Status409Conflict, BrowseErrorCodes.AgentOffline, "The agent is offline."),
        MaintenanceOutcome.AgentBusy => Problem(StatusCodes.Status409Conflict, "run_in_progress", "The agent is already running a backup or another operation."),
        MaintenanceOutcome.SnapshotTooRecent => Problem(StatusCodes.Status409Conflict, "snapshot_too_recent", "A snapshot is younger than the minimum age of the deletion protection."),
        MaintenanceOutcome.SnapshotUnknown => Problem(StatusCodes.Status409Conflict, "snapshot_unknown", "A snapshot is not a snapshot of this job."),
        MaintenanceOutcome.NotCancellable => Problem(StatusCodes.Status409Conflict, "not_cancellable", "The operation can no longer be cancelled."),
        _ => Results.Problem(
            statusCode: StatusCodes.Status502BadGateway,
            title: "The agent did not take the operation.",
            extensions: new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["code"] = BrowseErrorCodes.AgentError,
                ["message"] = string.IsNullOrEmpty(result.AgentMessage) ? null : result.AgentMessage,
            }),
    };

    private static bool TryUserId(HttpContext context, out Guid userId) =>
        Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out userId);

    private static IResult Problem(int status, string code, string title) =>
        Results.Problem(statusCode: status, title: title, extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = code });
}

/// <param name="SnapshotIds">Full ids (64 hexadecimal digits) of snapshots of the job, 1 to 100.</param>
/// <param name="Code">The current code of the user's authenticator app (TOTP).</param>
internal sealed record ScheduleDeletionApiRequest(IReadOnlyList<string>? SnapshotIds, string? Code)
{
    public override string ToString() => $"ScheduleDeletionApiRequest {{ SnapshotIds = {SnapshotIds?.Count ?? 0}, Code = *** }}";
}

/// <param name="MinimumRetentionDays">1 to 365, or null for the default (7).</param>
/// <param name="DeletionGraceHours">1 to 720, or null for the default (24).</param>
internal sealed record SaveProtectionApiRequest(int? MinimumRetentionDays, int? DeletionGraceHours, string? Code)
{
    public override string ToString() =>
        $"SaveProtectionApiRequest {{ MinimumRetentionDays = {MinimumRetentionDays}, DeletionGraceHours = {DeletionGraceHours}, Code = *** }}";
}
