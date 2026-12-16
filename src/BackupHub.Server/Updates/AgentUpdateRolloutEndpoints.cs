using BackupHub.Application.Audit;
using BackupHub.Application.Updates;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Updates;
using BackupHub.Infrastructure.Identity;
using BackupHub.Server.Auth;
using Microsoft.AspNetCore.Identity;

namespace BackupHub.Server.Updates;

/// <summary>
/// Rollouts of agent updates by waves (10b-3, F41; PROTOCOL.md, "Déploiement des mises à jour"). An administrator asks
/// for a rollout once, with a TOTP code (wrong codes count towards the lockout, S1); the server then asks the agents of
/// each wave one after the other, only when the previous wave ended. Every agent still verifies and installs its package
/// itself (10b-2). Changes are audited, accepted or not (S7); another tenant sees nothing (S19).
/// </summary>
internal static partial class AgentUpdateEndpoints
{
    private const string RolloutsPrefix = Prefix + "/rollouts";

    private static void MapRolloutEndpoints(RouteGroupBuilder group)
    {
        group.MapGet("/rollouts", ListRolloutsAsync).RequireAuthorization(AuthSetup.ReaderPolicy);
        group.MapGet("/rollouts/{id:guid}", GetRolloutAsync).RequireAuthorization(AuthSetup.ReaderPolicy);
        group.MapPost("/rollouts", CreateRolloutAsync).RequireAuthorization(AuthSetup.AdminPolicy).RequireRateLimiting(AuthSetup.RateLimitPolicy);
        group.MapPost("/rollouts/{id:guid}/cancel", CancelRolloutAsync).RequireAuthorization(AuthSetup.AdminPolicy);
    }

    /// <summary>Latest first, without the targets; <c>limit</c> 1 to 100 (20 by default).</summary>
    private static async Task<IResult> ListRolloutsAsync(int? limit, IAgentUpdateRollouts rollouts, CancellationToken cancellationToken)
    {
        var size = limit ?? 20;
        if (size is < 1 or > 100)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["limit"] = ["Between 1 and 100."] });
        }

        return Results.Ok((await rollouts.ListAsync(size, cancellationToken)).Select(ToRolloutResponse));
    }

    private static async Task<IResult> GetRolloutAsync(Guid id, IAgentUpdateRollouts rollouts, CancellationToken cancellationToken) =>
        await rollouts.GetAsync(id, cancellationToken) is { } rollout ? Results.Ok(ToRolloutResponse(rollout)) : Results.NotFound();

    /// <summary>
    /// 201 with the rollout (nothing is sent yet: the first wave goes out within seconds). 400 on a bad body, code or
    /// targets; 404 <c>package_not_found</c>; 409 <c>no_eligible_agent</c> (with the skipped agents), 403 <c>locked_out</c>.
    /// </summary>
    private static async Task<IResult> CreateRolloutAsync(
        CreateRolloutApiRequest? request,
        HttpContext context,
        UserManager<ApplicationUser> userManager,
        SecondFactorVerifier verifier,
        IAgentUpdateRollouts rollouts,
        IAuditLog audit,
        CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        var user = await userManager.GetUserAsync(context.User);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        if (request?.PackageId is not { } packageId || packageId == Guid.Empty)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["packageId"] = ["A package id."] });
        }

        var waveSize = request.WaveSize ?? 5;
        if (!AgentUpdateRollout.TryValidateWaveSize(waveSize))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["waveSize"] = [$"1 to {AgentUpdateRollout.MaxWaveSize}."] });
        }

        if (await verifier.VerifyAsync(user, request.Code, reason => AuditRolloutRefusalAsync(audit, user.Id, packageId, reason), UpdateCodeRequired) is { } refused)
        {
            return refused;
        }

        var creation = await rollouts.CreateAsync(
            new AgentUpdateRolloutRequest(packageId, request.AgentIds, request.GroupId, waveSize, request.PilotFirst ?? true, request.HaltOnFailure ?? true),
            user.Id,
            cancellationToken);
        switch (creation.Outcome)
        {
            case RolloutCreateOutcome.Created:
                return Results.Created($"{RolloutsPrefix}/{creation.Rollout!.Id}", ToRolloutResponse(creation.Rollout));
            case RolloutCreateOutcome.PackageNotFound:
                await AuditRolloutRefusalAsync(audit, user.Id, packageId, "package_not_found");
                return Problem(StatusCodes.Status404NotFound, "package_not_found", "No such package.");
            case RolloutCreateOutcome.InvalidTargets:
                await AuditRolloutRefusalAsync(audit, user.Id, packageId, "invalid_targets");
                return Results.ValidationProblem(creation.Errors!.ToDictionary(e => e.Key, e => e.Value, StringComparer.Ordinal));
            default:
                await AuditRolloutRefusalAsync(audit, user.Id, packageId, "no_eligible_agent");
                return Results.Problem(
                    statusCode: StatusCodes.Status409Conflict,
                    title: "No agent can take this package: they are revoked or of another platform.",
                    extensions: new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["code"] = "no_eligible_agent",
                        ["skipped"] = creation.Skipped!.Select(s => new { agentId = s.AgentId, agentName = s.AgentName, reason = s.SkipReason }).ToArray(),
                    });
        }
    }

    /// <summary>200 with the rollout; 404, or 409 <c>rollout_not_running</c> once it ended.</summary>
    private static async Task<IResult> CancelRolloutAsync(Guid id, HttpContext context, IAgentUpdateRollouts rollouts, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value, out var userId))
        {
            return Results.Unauthorized();
        }

        var result = await rollouts.CancelAsync(id, userId, cancellationToken);
        return result.Outcome switch
        {
            RolloutCancelOutcome.Cancelled => Results.Ok(ToRolloutResponse(result.Rollout!)),
            RolloutCancelOutcome.NotFound => Results.NotFound(),
            _ => Problem(StatusCodes.Status409Conflict, "rollout_not_running", "The rollout already ended."),
        };
    }

    private static Task AuditRolloutRefusalAsync(IAuditLog audit, Guid userId, Guid packageId, string reason) =>
        audit.WriteAsync(
            new AuditEvent(AuditAction.AgentUpdateRolloutRequested, false)
            {
                UserId = userId,
                Details = new Dictionary<string, string>(StringComparer.Ordinal) { ["packageId"] = packageId.ToString(), ["reason"] = reason },
            },
            CancellationToken.None);

    private static string Camel(string name) => char.ToLowerInvariant(name[0]) + name[1..];

    private static RolloutResponse ToRolloutResponse(AgentUpdateRolloutDto rollout) => new(
        rollout.Id,
        rollout.PackageId,
        rollout.Version,
        rollout.GroupId,
        rollout.WaveSize,
        rollout.PilotFirst,
        rollout.HaltOnFailure,
        Camel(rollout.Status.ToString()),
        rollout.Reason,
        rollout.RequestedBy,
        rollout.RequestedAt,
        rollout.FinishedAt,
        rollout.WaveCount,
        rollout.Counters,
        rollout.Targets?.Select(t => new RolloutTargetResponse(
            t.AgentId,
            t.AgentName,
            t.Wave,
            Camel(t.State.ToString()),
            t.SkipReason,
            t.UpdateId,
            t.UpdateStatus is { } status ? Camel(status.ToString()) : null,
            t.UpdateReason)).ToArray());
}

/// <param name="PackageId">A package uploaded for the platforms of the agents.</param>
/// <param name="AgentIds">The agents to update, or <paramref name="GroupId"/>, one of the two.</param>
/// <param name="WaveSize">Agents per wave, 1 to 50 (5 by default).</param>
/// <param name="PilotFirst">The first agent alone in a first wave (true by default).</param>
/// <param name="HaltOnFailure">A failed update stops the waves not yet sent (true by default).</param>
/// <param name="Code">The current code of the user's authenticator app (TOTP).</param>
internal sealed record CreateRolloutApiRequest(Guid? PackageId, IReadOnlyList<Guid>? AgentIds, Guid? GroupId, int? WaveSize, bool? PilotFirst, bool? HaltOnFailure, string? Code)
{
    public override string ToString() => $"CreateRolloutApiRequest {{ PackageId = {PackageId}, Code = *** }}";
}

/// <param name="Status"><c>running</c>, <c>completed</c>, <c>halted</c> or <c>cancelled</c>.</param>
/// <param name="Reason"><c>update_failed</c> (halted) or <c>cancelled</c>.</param>
/// <param name="Targets">Null in lists.</param>
internal sealed record RolloutResponse(
    Guid Id,
    Guid PackageId,
    string Version,
    Guid? GroupId,
    int WaveSize,
    bool PilotFirst,
    bool HaltOnFailure,
    string Status,
    string? Reason,
    Guid RequestedBy,
    DateTimeOffset RequestedAt,
    DateTimeOffset? FinishedAt,
    int WaveCount,
    AgentUpdateRolloutCounters Counters,
    IReadOnlyList<RolloutTargetResponse>? Targets);

/// <param name="State"><c>waiting</c>, <c>started</c> or <c>skipped</c>.</param>
/// <param name="SkipReason"><c>agent_offline</c>, <c>run_in_progress</c>, <c>update_in_progress</c>, <c>agent_revoked</c>, <c>package_wrong_platform</c>, <c>rollout_halted</c>, <c>rollout_cancelled</c>...</param>
/// <param name="UpdateStatus">Status of the agent's update, as in <c>GET /api/v1/agent-updates</c>.</param>
internal sealed record RolloutTargetResponse(
    Guid AgentId,
    string AgentName,
    int Wave,
    string State,
    string? SkipReason,
    Guid? UpdateId,
    string? UpdateStatus,
    string? UpdateReason);
