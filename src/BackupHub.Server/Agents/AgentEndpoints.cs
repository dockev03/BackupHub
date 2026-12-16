using System.Security.Claims;
using BackupHub.Application.Agents;
using BackupHub.Application.Audit;
using BackupHub.Application.Tenants;
using BackupHub.Domain.Agents;
using BackupHub.Domain.Audit;
using BackupHub.Infrastructure.Identity;
using BackupHub.Server.Auth;
using Microsoft.AspNetCore.Identity;

namespace BackupHub.Server.Agents;

/// <summary>
/// <c>/api/v1/agents</c>: the agents of the session's tenant (list, detail, rename, revoke) and their groups and tags.
/// Reading is open to every signed-in user, changes are for administrators (S19: another tenant's agent is not found).
/// <c>GET /api/v1/agents/{id}/fs</c> asks the agent for one level of a directory inside its own roots (S4).
/// </summary>
internal static class AgentEndpoints
{
    public static IEndpointRouteBuilder MapAgentEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/agents");
        group.MapGet(string.Empty, ListAsync).RequireAuthorization(AuthSetup.ReaderPolicy);
        group.MapGet("/{id:guid}", GetAsync).RequireAuthorization(AuthSetup.ReaderPolicy);
        group.MapGet("/{id:guid}/fs", BrowseAsync).RequireAuthorization(AuthSetup.ReaderPolicy);
        group.MapPatch("/{id:guid}", RenameAsync).RequireAuthorization(AuthSetup.AdminPolicy);
        group.MapPost("/{id:guid}/revoke", RevokeAsync).RequireAuthorization(AuthSetup.AdminPolicy);
        group.MapPut("/{id:guid}/groups", (Guid id, AssignLabelsRequest? request, HttpContext context, IAgentLabels labels, CancellationToken ct) =>
            AssignAsync(AgentLabelKind.Group, id, request, context, labels, ct)).RequireAuthorization(AuthSetup.AdminPolicy);
        group.MapPut("/{id:guid}/tags", (Guid id, AssignLabelsRequest? request, HttpContext context, IAgentLabels labels, CancellationToken ct) =>
            AssignAsync(AgentLabelKind.Tag, id, request, context, labels, ct)).RequireAuthorization(AuthSetup.AdminPolicy);

        MapLabels(endpoints, "/api/v1/agent-groups", AgentLabelKind.Group);
        MapLabels(endpoints, "/api/v1/agent-tags", AgentLabelKind.Tag);
        return endpoints;
    }

    private static void MapLabels(IEndpointRouteBuilder endpoints, string prefix, AgentLabelKind kind)
    {
        var group = endpoints.MapGroup(prefix);
        group.MapGet(string.Empty, async (IAgentLabels labels, CancellationToken ct) => Results.Ok(await labels.ListAsync(kind, ct)))
            .RequireAuthorization(AuthSetup.ReaderPolicy);
        group.MapPost(string.Empty, (LabelRequest? request, HttpContext context, IAgentLabels labels, CancellationToken ct) =>
            CreateLabelAsync(kind, prefix, request, context, labels, ct)).RequireAuthorization(AuthSetup.AdminPolicy);
        group.MapPatch("/{id:guid}", (Guid id, LabelRequest? request, HttpContext context, IAgentLabels labels, CancellationToken ct) =>
            UpdateLabelAsync(kind, id, request, context, labels, ct)).RequireAuthorization(AuthSetup.AdminPolicy);
        group.MapDelete("/{id:guid}", (Guid id, HttpContext context, IAgentLabels labels, CancellationToken ct) =>
            DeleteLabelAsync(kind, id, context, labels, ct)).RequireAuthorization(AuthSetup.AdminPolicy);
    }

    private static async Task<IResult> ListAsync(string? group, string? tag, string? status, string? q, IAgentDirectory directory, CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var groupId = ParseGuid(group, nameof(group), errors);
        var tagId = ParseGuid(tag, nameof(tag), errors);
        AgentPresence? presence = null;
        if (!string.IsNullOrEmpty(status))
        {
            if (Enum.TryParse<AgentPresence>(status, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed))
            {
                presence = parsed;
            }
            else
            {
                errors[nameof(status)] = [$"One of: {string.Join(", ", Enum.GetNames<AgentPresence>().Select(n => n.ToLowerInvariant()))}."];
            }
        }

        if (q is { Length: > AgentListFilter.SearchMaxLength })
        {
            errors[nameof(q)] = [$"At most {AgentListFilter.SearchMaxLength} characters."];
        }

        return errors.Count > 0
            ? Results.ValidationProblem(errors)
            : Results.Ok(await directory.ListAsync(new AgentListFilter(groupId, tagId, presence, q), cancellationToken));
    }

    private static async Task<IResult> GetAsync(Guid id, IAgentDirectory directory, CancellationToken cancellationToken) =>
        await directory.GetAsync(id, cancellationToken) is { } agent ? Results.Ok(agent) : Results.NotFound();

    /// <summary>
    /// One page of one directory level, metadata only. The path rules are the agent's (S4): the server only bounds the
    /// form. Every answer of the agent is audited, aggregated per minute; a request that reached no agent is not.
    /// </summary>
    private static async Task<IResult> BrowseAsync(
        Guid id,
        string? path,
        string? pageToken,
        HttpContext context,
        IAgentDirectory directory,
        IAgentCommands commands,
        ITenantContext tenant,
        DirectoryBrowseAuditThrottle auditThrottle,
        IAuditLog audit,
        CancellationToken cancellationToken)
    {
        path ??= string.Empty;
        pageToken ??= string.Empty;
        if (!ListDirectoryRequest.IsWellFormed(path, pageToken))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["path"] = [$"At most {ListDirectoryRequest.PathMaxLength} characters, no NUL character; page token: at most {ListDirectoryRequest.PageTokenMaxLength}."],
            });
        }

        if (!TryUserId(context, out var userId))
        {
            return Results.Unauthorized();
        }

        if (await directory.GetAsync(id, cancellationToken) is null)
        {
            return Results.NotFound();
        }

        var result = await commands.ListDirectoryAsync(tenant.TenantId, id, new ListDirectoryRequest(path, pageToken), cancellationToken);
        if (result.Reply is not { } reply)
        {
            return result.Failure switch
            {
                AgentCommandFailure.Offline or AgentCommandFailure.Disconnected => Problem(StatusCodes.Status409Conflict, BrowseErrorCodes.AgentOffline, "The agent is offline."),
                AgentCommandFailure.TimedOut => Problem(StatusCodes.Status504GatewayTimeout, BrowseErrorCodes.AgentTimeout, "The agent did not answer in time."),
                AgentCommandFailure.QueueFull => Busy(context),
                _ => Problem(StatusCodes.Status502BadGateway, BrowseErrorCodes.AgentError, "The agent's answer could not be used."),
            };
        }

        var success = reply.Status == AgentReplyStatus.Ok;
        if (auditThrottle.ShouldWrite(tenant.TenantId, userId, id, path, success))
        {
            await audit.WriteAsync(
                new AuditEvent(AuditAction.AgentDirectoryBrowsed, success)
                {
                    UserId = userId,
                    AgentId = id,
                    Target = path,
                    Details = new Dictionary<string, string>(StringComparer.Ordinal) { ["path"] = path, ["status"] = reply.Status.ToString() },
                },
                cancellationToken);
        }

        return reply.Status switch
        {
            AgentReplyStatus.Ok when reply.Directory is { } listing => Results.Ok(new DirectoryListingResponse(
                listing.Path,
                [.. listing.Entries.Select(e => new FsEntryResponse(e.Name, e.Type.ToString().ToLowerInvariant(), e.SizeBytes, e.ModifiedAt, e.Readable))],
                listing.NextPageToken)),
            AgentReplyStatus.ForbiddenPath => Problem(StatusCodes.Status403Forbidden, BrowseErrorCodes.ForbiddenPath, "This path is outside the agent's allowed roots, or excluded."),
            AgentReplyStatus.NotFound => Problem(StatusCodes.Status404NotFound, BrowseErrorCodes.PathNotFound, "No such directory on the agent."),
            AgentReplyStatus.Invalid => Problem(StatusCodes.Status400BadRequest, BrowseErrorCodes.InvalidPath, "The agent refused this path or page token."),
            AgentReplyStatus.Busy => Busy(context),
            _ => Problem(StatusCodes.Status502BadGateway, BrowseErrorCodes.AgentError, "The agent could not list this directory."),
        };
    }

    private static IResult Busy(HttpContext context)
    {
        context.Response.Headers.RetryAfter = "1";
        return Problem(StatusCodes.Status503ServiceUnavailable, BrowseErrorCodes.AgentBusy, "The agent is busy, try again.");
    }

    private static IResult Problem(int status, string code, string title) =>
        Results.Problem(statusCode: status, title: title, extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = code });

    private static async Task<IResult> RenameAsync(Guid id, RenameAgentRequest? request, HttpContext context, IAgentDirectory directory, CancellationToken cancellationToken)
    {
        if (!Agent.TryNormalizeName(request?.Name, out var name, out var error))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["name"] = [error] });
        }

        if (!TryUserId(context, out var userId))
        {
            return Results.Unauthorized();
        }

        return await directory.RenameAsync(id, name, userId, cancellationToken) == AgentRenameOutcome.NotFound ? Results.NotFound() : Results.NoContent();
    }

    /// <summary>
    /// Revokes the agent and its certificates, then closes its stream; it can no longer connect. Revoking a revoked
    /// agent changes nothing. An agent of another tenant is not found (S19). The administrator gives their current
    /// TOTP code again (10c-2, S1); a refused code is audited.
    /// </summary>
    private static async Task<IResult> RevokeAsync(
        Guid id,
        RevokeAgentRequest? request,
        HttpContext context,
        UserManager<ApplicationUser> userManager,
        SecondFactorVerifier verifier,
        IAgentDirectory directory,
        IAgentRevocation revocation,
        IAuditLog audit,
        CancellationToken cancellationToken)
    {
        if (await userManager.GetUserAsync(context.User) is not { } user)
        {
            return Results.Unauthorized();
        }

        if (await directory.GetAsync(id, cancellationToken) is null)
        {
            return Results.NotFound();
        }

        if (await verifier.VerifyAsync(user, request?.Code, reason => audit.WriteAsync(
                new AuditEvent(AuditAction.AgentRevoked, false)
                {
                    UserId = user.Id,
                    AgentId = id,
                    Details = new Dictionary<string, string>(StringComparer.Ordinal) { ["reason"] = reason },
                },
                CancellationToken.None), "The authenticator code is required to revoke an agent.") is { } refused)
        {
            return refused;
        }

        var outcome = await revocation.RevokeAsync(id, user.Id, cancellationToken);
        return outcome == AgentRevocationOutcome.NotFound ? Results.NotFound() : Results.NoContent();
    }

    private static async Task<IResult> AssignAsync(AgentLabelKind kind, Guid id, AssignLabelsRequest? request, HttpContext context, IAgentLabels labels, CancellationToken cancellationToken)
    {
        if (request?.Ids is not { } ids || ids.Count > AgentLabel.MaxPerKind)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["ids"] = [$"A list of at most {AgentLabel.MaxPerKind} identifiers."] });
        }

        if (!TryUserId(context, out var userId))
        {
            return Results.Unauthorized();
        }

        return await labels.AssignAsync(kind, id, ids, userId, cancellationToken) switch
        {
            AgentLabelOutcome.Done => Results.NoContent(),
            AgentLabelOutcome.NotFound => Results.NotFound(),
            _ => Results.ValidationProblem(new Dictionary<string, string[]> { ["ids"] = ["Unknown identifier."] }),
        };
    }

    private static async Task<IResult> CreateLabelAsync(AgentLabelKind kind, string prefix, LabelRequest? request, HttpContext context, IAgentLabels labels, CancellationToken cancellationToken)
    {
        if (Validate(request) is { } errors)
        {
            return Results.ValidationProblem(errors);
        }

        if (!TryUserId(context, out var userId))
        {
            return Results.Unauthorized();
        }

        var result = await labels.CreateAsync(kind, request!.Name!, request.Color, userId, cancellationToken);
        return result.Outcome == AgentLabelOutcome.Done
            ? Results.Created($"{prefix}/{result.Label!.Id}", result.Label)
            : Refused(result.Outcome);
    }

    private static async Task<IResult> UpdateLabelAsync(AgentLabelKind kind, Guid id, LabelRequest? request, HttpContext context, IAgentLabels labels, CancellationToken cancellationToken)
    {
        if (Validate(request) is { } errors)
        {
            return Results.ValidationProblem(errors);
        }

        if (!TryUserId(context, out var userId))
        {
            return Results.Unauthorized();
        }

        var result = await labels.UpdateAsync(kind, id, request!.Name!, request.Color, userId, cancellationToken);
        return result.Outcome == AgentLabelOutcome.Done ? Results.Ok(result.Label) : Refused(result.Outcome);
    }

    private static async Task<IResult> DeleteLabelAsync(AgentLabelKind kind, Guid id, HttpContext context, IAgentLabels labels, CancellationToken cancellationToken)
    {
        if (!TryUserId(context, out var userId))
        {
            return Results.Unauthorized();
        }

        var outcome = await labels.DeleteAsync(kind, id, userId, cancellationToken);
        return outcome == AgentLabelOutcome.Done ? Results.NoContent() : Refused(outcome);
    }

    private static IResult Refused(AgentLabelOutcome outcome) => outcome switch
    {
        AgentLabelOutcome.NotFound => Results.NotFound(),
        AgentLabelOutcome.DuplicateName => Results.Problem("A group or a tag of this kind already has this name.", statusCode: StatusCodes.Status409Conflict),
        AgentLabelOutcome.LimitReached => Results.Problem($"At most {AgentLabel.MaxPerKind} of them.", statusCode: StatusCodes.Status409Conflict),
        _ => Results.BadRequest(),
    };

    private static Dictionary<string, string[]>? Validate(LabelRequest? request)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (!AgentLabel.TryNormalizeName(request?.Name, out _, out var nameError))
        {
            errors["name"] = [nameError];
        }

        if (!AgentLabel.TryNormalizeColor(request?.Color, out _, out var colorError))
        {
            errors["color"] = [colorError];
        }

        return errors.Count > 0 ? errors : null;
    }

    private static Guid? ParseGuid(string? value, string name, Dictionary<string, string[]> errors)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        if (Guid.TryParse(value, out var id))
        {
            return id;
        }

        errors[name] = ["An identifier."];
        return null;
    }

    private static bool TryUserId(HttpContext context, out Guid userId) =>
        Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out userId);
}

internal sealed record RenameAgentRequest(string? Name);

internal sealed record LabelRequest(string? Name, string? Color);

internal sealed record AssignLabelsRequest(IReadOnlyList<Guid>? Ids);

/// <summary>Stable <c>code</c> of the problem details of <c>GET /api/v1/agents/{id}/fs</c>, read by the front.</summary>
internal static class BrowseErrorCodes
{
    public const string AgentOffline = "agent_offline";
    public const string AgentTimeout = "agent_timeout";
    public const string AgentBusy = "agent_busy";
    public const string AgentError = "agent_error";
    public const string ForbiddenPath = "forbidden_path";
    public const string PathNotFound = "path_not_found";
    public const string InvalidPath = "invalid_path";
}

internal sealed record DirectoryListingResponse(string Path, IReadOnlyList<FsEntryResponse> Entries, string? NextPageToken);

/// <summary><c>Type</c>: <c>file</c>, <c>directory</c>, <c>symlink</c> or <c>other</c>.</summary>
internal sealed record FsEntryResponse(string Name, string Type, long SizeBytes, DateTimeOffset? ModifiedAt, bool Readable);

/// <param name="Code">The administrator's current TOTP code (10c-2).</param>
internal sealed record RevokeAgentRequest(string? Code);
