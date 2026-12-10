using System.Security.Claims;
using BackupHub.Application.Destinations;
using BackupHub.Domain.Destinations;
using BackupHub.Infrastructure.Destinations;
using BackupHub.Server.Auth;
using BackupHub.Server.Configuration;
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
        group.MapDelete("/{id:guid}", DeleteAsync).RequireAuthorization(AuthSetup.AdminPolicy);
        group.MapPut("/{id:guid}/token", SetTokenAsync).RequireAuthorization(AuthSetup.AdminPolicy);
        group.MapPost("/{id:guid}/oauth/start", StartAsync).RequireAuthorization(AuthSetup.AdminPolicy);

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

    private static async Task<IResult> DeleteAsync(Guid id, HttpContext context, IDestinations destinations, CancellationToken cancellationToken)
    {
        if (!TryUserId(context, out var userId))
        {
            return Results.Unauthorized();
        }

        var outcome = await destinations.DeleteAsync(id, userId, cancellationToken);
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
        _ => Results.BadRequest(),
    };

    private static bool TryUserId(HttpContext context, out Guid userId) =>
        Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out userId);
}

internal sealed record CreateDestinationRequest(string? Name, string? RootFolder, string? ClientId, string? ClientSecret);

internal sealed record UpdateDestinationRequest(string? Name, string? RootFolder);

internal sealed record SetTokenRequest(string? Token);

internal sealed record StartOAuthResponse(string AuthorizationUrl);
