using System.Security.Claims;
using BackupHub.Application.Agents;
using BackupHub.Application.Audit;
using BackupHub.Application.Tenants;
using BackupHub.Application.Updates;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Updates;
using BackupHub.Infrastructure.Identity;
using BackupHub.Infrastructure.Updates;
using BackupHub.Server.Agents;
using BackupHub.Server.Auth;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace BackupHub.Server.Updates;

/// <summary>
/// Remote agent updates (10b-2, F41, S11; PROTOCOL.md, "Mise à jour de l'agent"). An administrator uploads a signed
/// package (<c>application/octet-stream</c> body, the <c>.minisig</c> file in base64 in <c>X-Package-Signature</c>), then
/// asks an agent to install it, giving a TOTP code again (wrong codes count towards the lockout, S1). The agent
/// downloads the package on its own mTLS channel and checks it itself: the server never vouches for a package. Every
/// change is audited, accepted or not (S7). Reading is open to every signed-in user; another tenant's agent, package or
/// update is not found (S19).
/// </summary>
internal static class AgentUpdateEndpoints
{
    public const string SignatureHeader = "X-Package-Signature";

    private const string Prefix = "/api/v1/agent-updates";

    public static IEndpointRouteBuilder MapAgentUpdateEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/v1/agents/{id:guid}/update", UpdateAsync)
            .RequireAuthorization(AuthSetup.AdminPolicy).RequireRateLimiting(AuthSetup.RateLimitPolicy);
        var group = endpoints.MapGroup(Prefix);
        group.MapGet(string.Empty, ListAsync).RequireAuthorization(AuthSetup.ReaderPolicy);
        group.MapGet("/{id:guid}", GetAsync).RequireAuthorization(AuthSetup.ReaderPolicy);
        group.MapGet("/packages", ListPackagesAsync).RequireAuthorization(AuthSetup.ReaderPolicy);
        group.MapPost("/packages", UploadAsync).RequireAuthorization(AuthSetup.AdminPolicy);
        group.MapDelete("/packages/{id:guid}", DeletePackageAsync).RequireAuthorization(AuthSetup.AdminPolicy);
        return endpoints;
    }

    /// <summary>Latest first; <c>limit</c> 1 to 200 (50 by default), optionally of one agent.</summary>
    private static async Task<IResult> ListAsync(Guid? agentId, int? limit, IAgentUpdates updates, CancellationToken cancellationToken)
    {
        var size = limit ?? 50;
        if (size is < 1 or > 200)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["limit"] = ["Between 1 and 200."] });
        }

        return Results.Ok((await updates.ListAsync(agentId, size, cancellationToken)).Select(ToResponse));
    }

    private static async Task<IResult> GetAsync(Guid id, IAgentUpdates updates, CancellationToken cancellationToken) =>
        await updates.GetAsync(id, cancellationToken) is { } update ? Results.Ok(ToResponse(update)) : Results.NotFound();

    private static async Task<IResult> ListPackagesAsync(IAgentUpdates updates, CancellationToken cancellationToken) =>
        Results.Ok(await updates.ListPackagesAsync(cancellationToken));

    /// <summary>201 with the package; 400 <c>invalid_signature</c> or <c>invalid_size</c>, 409 <c>package_exists</c>, 413 when too large.</summary>
    private static async Task<IResult> UploadAsync(
        HttpContext context,
        IAgentUpdates updates,
        IOptions<UpdatesOptions> options,
        IAuditLog audit,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
        {
            return Results.Unauthorized();
        }

        var maxBytes = options.Value.MaxPackageBytes;
        var signature = ReadSignatureHeader(context.Request);
        if (signature is null)
        {
            await AuditUploadRefusalAsync(audit, userId, "invalid_signature");
            return Problem(StatusCodes.Status400BadRequest, "invalid_signature", $"The {SignatureHeader} header must carry the package's .minisig file in base64.");
        }

        if (context.Request.ContentLength > maxBytes)
        {
            await AuditUploadRefusalAsync(audit, userId, "too_large");
            return Problem(StatusCodes.Status413PayloadTooLarge, "package_too_large", "The package is too large.");
        }

        // Kestrel's default limit (30 MB) is too low for a package: this request only may send up to the package limit.
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        {
            limit.MaxRequestBodySize = maxBytes;
        }

        PackageUploadResult result;
        try
        {
            result = await updates.UploadPackageAsync(context.Request.Body, signature, userId, cancellationToken);
        }
        catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            await AuditUploadRefusalAsync(audit, userId, "too_large");
            return Problem(StatusCodes.Status413PayloadTooLarge, "package_too_large", "The package is too large.");
        }

        if (result.Outcome != PackageUploadOutcome.Uploaded)
        {
            var code = result.Outcome switch
            {
                PackageUploadOutcome.InvalidSignature => "invalid_signature",
                PackageUploadOutcome.InvalidSize => "invalid_size",
                _ => "package_exists",
            };
            await AuditUploadRefusalAsync(audit, userId, code);
            return result.Outcome switch
            {
                PackageUploadOutcome.InvalidSignature => Problem(StatusCodes.Status400BadRequest, code, "The signature is not a minisign signature with a signed comment product=… version=X.Y.Z rid=…."),
                PackageUploadOutcome.InvalidSize => Problem(StatusCodes.Status400BadRequest, code, "The package is empty or too large."),
                _ => Problem(StatusCodes.Status409Conflict, code, "A package of this product, version and platform exists."),
            };
        }

        var package = result.Package!;
        await audit.WriteAsync(
            new AuditEvent(AuditAction.AgentUpdatePackageUploaded, true)
            {
                UserId = userId,
                Target = package.Version,
                Details = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["packageId"] = package.Id.ToString(),
                    ["product"] = package.Product,
                    ["rid"] = package.Rid,
                    ["sha256"] = package.Sha256,
                    ["sizeBytes"] = package.SizeBytes.ToString(System.Globalization.CultureInfo.InvariantCulture),
                },
            },
            CancellationToken.None);
        return Results.Created($"{Prefix}/packages/{package.Id}", package);
    }

    /// <summary>204; 409 <c>package_in_use</c> while an update to it is in progress.</summary>
    private static async Task<IResult> DeletePackageAsync(Guid id, HttpContext context, IAgentUpdates updates, IAuditLog audit, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
        {
            return Results.Unauthorized();
        }

        var package = (await updates.ListPackagesAsync(cancellationToken)).FirstOrDefault(p => p.Id == id);
        var outcome = await updates.DeletePackageAsync(id, cancellationToken);
        if (outcome == PackageDeleteOutcome.NotFound)
        {
            return Results.NotFound();
        }

        var details = new Dictionary<string, string>(StringComparer.Ordinal) { ["packageId"] = id.ToString(), ["rid"] = package?.Rid ?? string.Empty };
        if (outcome == PackageDeleteOutcome.InUse)
        {
            details["reason"] = "package_in_use";
        }

        await audit.WriteAsync(
            new AuditEvent(AuditAction.AgentUpdatePackageDeleted, outcome == PackageDeleteOutcome.Deleted) { UserId = userId, Target = package?.Version, Details = details },
            CancellationToken.None);
        return outcome == PackageDeleteOutcome.Deleted
            ? Results.NoContent()
            : Problem(StatusCodes.Status409Conflict, "package_in_use", "An agent update to this package is in progress.");
    }

    /// <summary>202 with the update once the agent took it: it goes on on the agent and reports by events.</summary>
    private static async Task<IResult> UpdateAsync(
        Guid id,
        UpdateAgentApiRequest? request,
        HttpContext context,
        UserManager<ApplicationUser> userManager,
        IAgentUpdates updates,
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

        if (request?.PackageId is not { } packageId || packageId == Guid.Empty)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["packageId"] = ["A package id."] });
        }

        // Installing code on a machine: the administrator proves it is them again (S11).
        var code = request.Code?.Replace(" ", string.Empty, StringComparison.Ordinal).Replace("-", string.Empty, StringComparison.Ordinal);
        if (string.IsNullOrEmpty(code) || code.Length > 16)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["code"] = ["The authenticator code is required to update an agent."] });
        }

        if (await userManager.IsLockedOutAsync(user))
        {
            await AuditRequestRefusalAsync(audit, user.Id, id, packageId, "locked_out");
            return Problem(StatusCodes.Status403Forbidden, "locked_out", "The account is locked: try again later.");
        }

        var valid = user.TwoFactorEnabled
            && await userManager.VerifyTwoFactorTokenAsync(user, userManager.Options.Tokens.AuthenticatorTokenProvider, code);
        if (!valid)
        {
            // Counted like a failed sign-in: guessing codes here locks the account as the login page would (S1).
            await userManager.AccessFailedAsync(user);
            await AuditRequestRefusalAsync(audit, user.Id, id, packageId, "invalid_code");
            return Problem(StatusCodes.Status400BadRequest, "invalid_code", "Invalid code.");
        }

        await userManager.ResetAccessFailedCountAsync(user);

        var prepared = await updates.PrepareAsync(id, packageId, user.Id, cancellationToken);
        if (prepared.Outcome != AgentUpdateOutcome.Prepared)
        {
            if (prepared.Outcome != AgentUpdateOutcome.AgentNotFound)
            {
                await AuditRequestRefusalAsync(audit, user.Id, id, packageId, Code(prepared.Outcome));
            }

            return prepared.Outcome switch
            {
                AgentUpdateOutcome.AgentNotFound => Results.NotFound(),
                AgentUpdateOutcome.PackageNotFound => Problem(StatusCodes.Status404NotFound, Code(prepared.Outcome), "No such package."),
                AgentUpdateOutcome.AgentRevoked => Problem(StatusCodes.Status409Conflict, Code(prepared.Outcome), "The agent is revoked."),
                AgentUpdateOutcome.WrongPlatform => Problem(StatusCodes.Status409Conflict, Code(prepared.Outcome), "The package is for another platform than the agent's."),
                _ => Problem(StatusCodes.Status409Conflict, Code(prepared.Outcome), "An update of this agent is already in progress."),
            };
        }

        var update = prepared.Update!;
        var result = await commands.UpdateAgentAsync(tenant.TenantId, id, prepared.Request!, cancellationToken);
        var accepted = result.Reply is { Status: AgentReplyStatus.Ok, Acknowledged: true };
        var outcome = result.Reply is { } answered ? answered.Status.ToString() : result.Failure.ToString();
        string? refusal = null;
        if (!accepted)
        {
            refusal = result.Reply?.Status switch
            {
                AgentReplyStatus.Busy => "run_in_progress",
                AgentReplyStatus.Disabled => "update_disabled",
                AgentReplyStatus.Unsupported => "agent_cannot_update",
                null when result.Failure is AgentCommandFailure.Offline or AgentCommandFailure.Disconnected => BrowseErrorCodes.AgentOffline,
                null when result.Failure is AgentCommandFailure.TimedOut => BrowseErrorCodes.AgentTimeout,
                _ => BrowseErrorCodes.AgentError,
            };
            await updates.MarkNotStartedAsync(update.Id, refusal, CancellationToken.None);
        }

        var details = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["updateId"] = update.Id.ToString(),
            ["packageId"] = packageId.ToString(),
            ["fromVersion"] = update.FromVersion,
            ["result"] = outcome,
        };
        if (refusal is not null)
        {
            details["reason"] = refusal;
        }

        await audit.WriteAsync(
            new AuditEvent(AuditAction.AgentUpdateRequested, accepted) { UserId = user.Id, AgentId = id, Target = update.ToVersion, Details = details },
            CancellationToken.None);

        if (accepted)
        {
            return Results.Accepted($"{Prefix}/{update.Id}", ToResponse(update));
        }

        return refusal switch
        {
            "run_in_progress" => Problem(StatusCodes.Status409Conflict, refusal, "The agent is running a backup, a restore or another update."),
            "update_disabled" => Problem(StatusCodes.Status409Conflict, refusal, "Remote updates are disabled on this agent: updates.allowRemoteUpdate is false in its agent.json."),
            "agent_cannot_update" => Problem(StatusCodes.Status409Conflict, refusal, "The agent cannot update itself: too old, or not run as a service."),
            BrowseErrorCodes.AgentOffline => Problem(StatusCodes.Status409Conflict, refusal, "The agent is offline."),
            BrowseErrorCodes.AgentTimeout => Problem(StatusCodes.Status504GatewayTimeout, refusal, "The agent did not answer in time."),
            _ => Problem(StatusCodes.Status502BadGateway, BrowseErrorCodes.AgentError, "The agent refused the request."),
        };
    }

    /// <summary>The <c>.minisig</c> file, decoded from base64; null when absent or unreadable.</summary>
    private static string? ReadSignatureHeader(HttpRequest request)
    {
        var header = request.Headers[SignatureHeader].ToString();
        if (header.Length is 0 or > AgentUpdatePackage.SignatureMaxLength * 2)
        {
            return null;
        }

        try
        {
            var text = new System.Text.UTF8Encoding(false, true).GetString(Convert.FromBase64String(header));
            return AgentUpdatePackage.ReadSignature(text) is null ? null : text;
        }
        catch (Exception e) when (e is FormatException or ArgumentException)
        {
            return null;
        }
    }

    private static string Code(AgentUpdateOutcome outcome) => outcome switch
    {
        AgentUpdateOutcome.PackageNotFound => "package_not_found",
        AgentUpdateOutcome.AgentRevoked => "agent_revoked",
        AgentUpdateOutcome.WrongPlatform => "package_wrong_platform",
        AgentUpdateOutcome.InProgress => "update_in_progress",
        _ => "refused",
    };

    private static Task AuditUploadRefusalAsync(IAuditLog audit, Guid userId, string reason) =>
        audit.WriteAsync(
            new AuditEvent(AuditAction.AgentUpdatePackageUploaded, false)
            {
                UserId = userId,
                Details = new Dictionary<string, string>(StringComparer.Ordinal) { ["reason"] = reason },
            },
            CancellationToken.None);

    private static Task AuditRequestRefusalAsync(IAuditLog audit, Guid userId, Guid agentId, Guid packageId, string reason) =>
        audit.WriteAsync(
            new AuditEvent(AuditAction.AgentUpdateRequested, false)
            {
                UserId = userId,
                AgentId = agentId,
                Details = new Dictionary<string, string>(StringComparer.Ordinal) { ["packageId"] = packageId.ToString(), ["reason"] = reason },
            },
            CancellationToken.None);

    private static AgentUpdateResponse ToResponse(AgentUpdateDto update) => new(
        update.Id,
        update.AgentId,
        update.PackageId,
        update.FromVersion,
        update.ToVersion,
        char.ToLowerInvariant(update.Status.ToString()[0]) + update.Status.ToString()[1..],
        update.Reason,
        update.RequestedBy,
        update.RequestedAt,
        update.LastSeenAt,
        update.FinishedAt);

    private static IResult Problem(int status, string code, string title) =>
        Results.Problem(statusCode: status, title: title, extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = code });
}

/// <param name="PackageId">A package uploaded for the agent's platform.</param>
/// <param name="Code">The current code of the user's authenticator app (TOTP).</param>
internal sealed record UpdateAgentApiRequest(Guid? PackageId, string? Code)
{
    public override string ToString() => $"UpdateAgentApiRequest {{ PackageId = {PackageId}, Code = *** }}";
}

/// <param name="Status"><c>pending</c>, <c>downloading</c>, <c>installing</c>, <c>succeeded</c>, <c>rolledBack</c>, <c>rejected</c> or <c>failed</c>.</param>
/// <param name="Reason">Stable code of the end (<c>invalid_signature</c>, <c>no_reconnection</c>, <c>timed_out</c>...), if any.</param>
internal sealed record AgentUpdateResponse(
    Guid Id,
    Guid AgentId,
    Guid PackageId,
    string FromVersion,
    string ToVersion,
    string Status,
    string? Reason,
    Guid RequestedBy,
    DateTimeOffset RequestedAt,
    DateTimeOffset LastSeenAt,
    DateTimeOffset? FinishedAt);
