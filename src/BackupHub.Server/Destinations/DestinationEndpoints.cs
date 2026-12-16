using System.Security.Claims;
using BackupHub.Application.Agents;
using BackupHub.Application.Audit;
using BackupHub.Application.Destinations;
using BackupHub.Application.Tenants;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Destinations;
using BackupHub.Infrastructure.Destinations;
using BackupHub.Infrastructure.Identity;
using BackupHub.Server.Agents;
using BackupHub.Server.Auth;
using BackupHub.Server.Configuration;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace BackupHub.Server.Destinations;

/// <summary>
/// <c>/api/v1/destinations</c>: the places backups go. Reading is open to every signed-in user, changes are for
/// administrators (S19: another tenant's destination is not found). No response carries the client secret or a token.
/// </summary>
internal static class DestinationEndpoints
{
    private const string Prefix = "/api/v1/destinations";

    /// <summary>Where the browser lands after the OAuth callback; a fixed relative path, never taken from the request.</summary>
    private const string UiPath = "/destinations";

    public static IEndpointRouteBuilder MapDestinationEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup(Prefix);
        group.MapGet(string.Empty, ListAsync).RequireAuthorization(AuthSetup.ReaderPolicy);
        group.MapGet("/oauth/availability", AvailabilityAsync).RequireAuthorization(AuthSetup.ReaderPolicy);
        group.MapGet("/{id:guid}", GetAsync).RequireAuthorization(AuthSetup.ReaderPolicy);
        group.MapPost(string.Empty, CreateAsync).RequireAuthorization(AuthSetup.AdminPolicy);
        group.MapPatch("/{id:guid}", UpdateAsync).RequireAuthorization(AuthSetup.AdminPolicy);
        group.MapPost("/{id:guid}/delete", DeleteAsync).RequireAuthorization(AuthSetup.AdminPolicy);
        group.MapPut("/{id:guid}/token", SetTokenAsync).RequireAuthorization(AuthSetup.AdminPolicy);
        group.MapPost("/{id:guid}/oauth/start", StartAsync).RequireAuthorization(AuthSetup.AdminPolicy);
        group.MapPost("/{id:guid}/test", TestAsync).RequireAuthorization(AuthSetup.AdminPolicy);

        // Reached from Google without a session cookie (SameSite=Strict): the signed state is the credential (ADR-0016).
        group.MapGet("/oauth/callback", CallbackAsync).AllowAnonymous().RequireRateLimiting(AuthSetup.RateLimitPolicy);
        return endpoints;
    }

    private static async Task<IResult> ListAsync(IDestinations destinations, CancellationToken cancellationToken) =>
        Results.Ok(await destinations.ListAsync(cancellationToken));

    private static async Task<IResult> GetAsync(Guid id, IDestinations destinations, CancellationToken cancellationToken) =>
        await destinations.GetAsync(id, cancellationToken) is { } destination ? Results.Ok(destination) : Results.NotFound();

    private static IResult AvailabilityAsync(IOptions<ServerOptions> server, IOptions<GoogleOAuthOptions> google) =>
        Results.Ok(OAuthRedirect.Evaluate(server.Value.PublicUrl, google.Value.Scope));

    private static async Task<IResult> CreateAsync(
        CreateDestinationRequest? request,
        HttpContext context,
        IDestinations destinations,
        CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        Validate(request?.Name, request?.RootFolder, errors, out var name, out var rootFolder);
        if (!Destination.TryNormalizeClientCredential(request?.ClientId, "client id", out var clientId, out var clientIdError))
        {
            errors["clientId"] = [clientIdError];
        }

        if (!Destination.TryNormalizeClientCredential(request?.ClientSecret, "client secret", out var clientSecret, out var secretError))
        {
            errors["clientSecret"] = [secretError];
        }

        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        if (!TryUserId(context, out var userId))
        {
            return Results.Unauthorized();
        }

        var result = await destinations.CreateAsync(name, rootFolder, clientId, clientSecret, userId, cancellationToken);
        return result.Outcome == DestinationOutcome.Done
            ? Results.Created($"{Prefix}/{result.Destination!.Id}", result.Destination)
            : Refused(result.Outcome);
    }

    private static async Task<IResult> UpdateAsync(
        Guid id,
        UpdateDestinationRequest? request,
        HttpContext context,
        IDestinations destinations,
        CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        Validate(request?.Name, request?.RootFolder, errors, out var name, out var rootFolder);
        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        if (!TryUserId(context, out var userId))
        {
            return Results.Unauthorized();
        }

        var result = await destinations.UpdateAsync(id, name, rootFolder, userId, cancellationToken);
        return result.Outcome == DestinationOutcome.Done ? Results.Ok(result.Destination) : Refused(result.Outcome);
    }

    /// <summary>
    /// Deleting a destination loses the server's access to its backups: the administrator gives their current TOTP
    /// code again (10c-2, S1); a refused code is audited.
    /// </summary>
    private static async Task<IResult> DeleteAsync(
        Guid id,
        DeleteDestinationRequest? request,
        HttpContext context,
        UserManager<ApplicationUser> userManager,
        SecondFactorVerifier verifier,
        IDestinations destinations,
        IAuditLog audit,
        CancellationToken cancellationToken)
    {
        if (await userManager.GetUserAsync(context.User) is not { } user)
        {
            return Results.Unauthorized();
        }

        if (await verifier.VerifyAsync(user, request?.Code, reason => audit.WriteAsync(
                new AuditEvent(AuditAction.DestinationDeleted, false)
                {
                    UserId = user.Id,
                    Target = id.ToString(),
                    Details = new Dictionary<string, string>(StringComparer.Ordinal) { ["destinationId"] = id.ToString(), ["reason"] = reason },
                },
                CancellationToken.None), "The authenticator code is required to delete a destination.") is { } refused)
        {
            return refused;
        }

        var outcome = await destinations.DeleteAsync(id, user.Id, cancellationToken);
        return outcome == DestinationOutcome.Done ? Results.NoContent() : Refused(outcome);
    }

    /// <summary>The fallback: the text printed by <c>rclone authorize</c>, pasted by the administrator.</summary>
    private static async Task<IResult> SetTokenAsync(
        Guid id,
        SetTokenRequest? request,
        HttpContext context,
        IDestinations destinations,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (!RcloneTokenParser.TryParse(request?.Token, time.GetUtcNow(), out var token, out var error))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["token"] = [error] });
        }

        if (!TryUserId(context, out var userId))
        {
            return Results.Unauthorized();
        }

        var result = await destinations.SetTokenAsync(id, token!, userId, cancellationToken);
        return result.Outcome == DestinationOutcome.Done ? Results.Ok(result.Destination) : Refused(result.Outcome);
    }

    private static async Task<IResult> StartAsync(
        Guid id,
        HttpContext context,
        IDestinationOAuth oauth,
        IOptions<ServerOptions> server,
        IOptions<GoogleOAuthOptions> google,
        CancellationToken cancellationToken)
    {
        var availability = OAuthRedirect.Evaluate(server.Value.PublicUrl, google.Value.Scope);
        if (!availability.Available)
        {
            return Results.Problem(
                "The integrated OAuth flow needs a public HTTPS URL with a DNS name: paste the token printed by rclone authorize instead.",
                statusCode: StatusCodes.Status409Conflict,
                extensions: new Dictionary<string, object?> { ["code"] = "oauth_unavailable", ["reason"] = availability.Reason });
        }

        if (!TryUserId(context, out var userId))
        {
            return Results.Unauthorized();
        }

        var result = await oauth.StartAsync(id, availability.RedirectUri!, userId, cancellationToken);
        // The URL carries the one-use state: no cache may keep it.
        context.Response.Headers.CacheControl = "no-store";
        return result.Outcome == OAuthStartOutcome.Started ? Results.Ok(new StartOAuthResponse(result.AuthorizationUrl!)) : Results.NotFound();
    }

    private static async Task<IResult> CallbackAsync(
        string? state,
        string? code,
        string? error,
        HttpContext context,
        IDestinationOAuth oauth,
        IOptions<ServerOptions> server,
        IOptions<GoogleOAuthOptions> google,
        CancellationToken cancellationToken)
    {
        // Nothing of the query is reflected: the browser goes back to the UI with a stable code.
        context.Response.Headers.CacheControl = "no-store";
        var availability = OAuthRedirect.Evaluate(server.Value.PublicUrl, google.Value.Scope);
        if (!availability.Available)
        {
            return Results.Redirect($"{UiPath}?oauth={OAuthCompletion.StateInvalid}");
        }

        var completion = await oauth.CompleteAsync(state, code, error, availability.RedirectUri!, cancellationToken);
        var id = completion.DestinationId is { } destinationId ? $"&id={destinationId:D}" : string.Empty;
        return Results.Redirect($"{UiPath}?oauth={(completion.Succeeded ? "ok" : completion.Code)}{id}");
    }

    /// <summary>
    /// Asks an online agent of the tenant to run <c>rclone lsd</c> on the destination. The request carries no secret:
    /// the agent fetches them once with <c>GetDestinationSecrets</c> while the test waits (S5). A test that ran answers
    /// 200, succeeded or not; every attempt that reached an agent's stream is audited.
    /// </summary>
    private static async Task<IResult> TestAsync(
        Guid id,
        Guid? agentId,
        HttpContext context,
        IDestinations destinations,
        IAgentDirectory agents,
        IAgentCommands commands,
        ITenantContext tenant,
        IAuditLog audit,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (agentId is not { } agent || agent == Guid.Empty)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["agentId"] = ["The agent that runs the test is required."] });
        }

        if (!TryUserId(context, out var userId))
        {
            return Results.Unauthorized();
        }

        if (await destinations.GetAsync(id, cancellationToken) is not { } destination)
        {
            return Problem(StatusCodes.Status404NotFound, TestErrorCodes.DestinationNotFound, "No such destination.");
        }

        if (await agents.GetAsync(agent, cancellationToken) is null)
        {
            return Problem(StatusCodes.Status404NotFound, TestErrorCodes.AgentNotFound, "No such agent.");
        }

        if (destination.Status != DestinationStatus.Connected)
        {
            return Problem(StatusCodes.Status409Conflict, TestErrorCodes.DestinationNotConnected, "The destination has no token yet: authorize it first.");
        }

        var started = time.GetTimestamp();
        var result = await commands.TestDestinationAsync(tenant.TenantId, agent, new TestDestinationRequest(id), cancellationToken);
        var durationMs = (long)time.GetElapsedTime(started).TotalMilliseconds;
        if (result.Failure is not AgentCommandFailure.Offline)
        {
            // The request reached the stream: the agent may have fetched the secrets, the attempt is recorded.
            var details = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["destinationId"] = id.ToString(),
                ["result"] = result.Reply is { } answered ? answered.Status.ToString() : result.Failure.ToString(),
            };
            await audit.WriteAsync(
                new AuditEvent(AuditAction.DestinationTested, result.Reply?.Status == AgentReplyStatus.Ok)
                {
                    UserId = userId,
                    AgentId = agent,
                    Target = destination.Name,
                    Details = details,
                },
                CancellationToken.None);
        }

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

        return reply.Status switch
        {
            AgentReplyStatus.Ok => Results.Ok(new DestinationTestResponse(true, TestErrorCodes.Ok, null, durationMs)),
            AgentReplyStatus.Destination => Results.Ok(new DestinationTestResponse(false, TestErrorCodes.DestinationError, NullIfEmpty(reply.Message), durationMs)),
            AgentReplyStatus.Busy => Busy(context),
            // The agent could not run the test (rclone missing, secrets refused, protocol too old...): its text helps.
            _ => Results.Problem(
                statusCode: StatusCodes.Status502BadGateway,
                title: "The agent could not run the test.",
                extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = BrowseErrorCodes.AgentError, ["message"] = NullIfEmpty(reply.Message) }),
        };
    }

    private static string? NullIfEmpty(string value) => value.Length == 0 ? null : value;

    private static IResult Busy(HttpContext context)
    {
        context.Response.Headers.RetryAfter = "1";
        return Problem(StatusCodes.Status503ServiceUnavailable, BrowseErrorCodes.AgentBusy, "The agent is busy, try again.");
    }

    private static IResult Problem(int status, string code, string title) =>
        Results.Problem(statusCode: status, title: title, extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = code });

    private static void Validate(string? name, string? folder, Dictionary<string, string[]> errors, out string normalizedName, out string normalizedFolder)
    {
        if (!Destination.TryNormalizeName(name, out normalizedName, out var nameError))
        {
            errors["name"] = [nameError];
        }

        if (!Destination.TryNormalizeRootFolder(folder, out normalizedFolder, out var folderError))
        {
            errors["rootFolder"] = [folderError];
        }
    }

    private static IResult Refused(DestinationOutcome outcome) => outcome switch
    {
        DestinationOutcome.NotFound => Results.NotFound(),
        DestinationOutcome.DuplicateName => Results.Problem(
            "A destination already has this name.",
            statusCode: StatusCodes.Status409Conflict,
            extensions: new Dictionary<string, object?> { ["code"] = "name_taken" }),
        DestinationOutcome.InUse => Results.Problem(
            "A backup job uses this destination: delete the job first.",
            statusCode: StatusCodes.Status409Conflict,
            extensions: new Dictionary<string, object?> { ["code"] = "destination_in_use" }),
        DestinationOutcome.HasRepositories => Results.Problem(
            "A repository with backups lives in this destination.",
            statusCode: StatusCodes.Status409Conflict,
            extensions: new Dictionary<string, object?> { ["code"] = "destination_has_repositories" }),
        _ => Results.BadRequest(),
    };

    private static bool TryUserId(HttpContext context, out Guid userId) =>
        Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out userId);
}

internal sealed record CreateDestinationRequest(string? Name, string? RootFolder, string? ClientId, string? ClientSecret);

internal sealed record UpdateDestinationRequest(string? Name, string? RootFolder);

internal sealed record SetTokenRequest(string? Token);

internal sealed record StartOAuthResponse(string AuthorizationUrl);

/// <param name="Succeeded">rclone listed the destination.</param>
/// <param name="Code"><c>ok</c> or <c>destination_error</c>.</param>
/// <param name="Message">On failure, the last line printed by rclone, secrets masked by the agent; otherwise null.</param>
internal sealed record DestinationTestResponse(bool Succeeded, string Code, string? Message, long DurationMs);

internal static class TestErrorCodes
{
    public const string Ok = "ok";
    public const string DestinationError = "destination_error";
    public const string DestinationNotFound = "destination_not_found";
    public const string AgentNotFound = "agent_not_found";
    public const string DestinationNotConnected = "destination_not_connected";
}

/// <param name="Code">The administrator's current TOTP code (10c-2).</param>
internal sealed record DeleteDestinationRequest(string? Code);
