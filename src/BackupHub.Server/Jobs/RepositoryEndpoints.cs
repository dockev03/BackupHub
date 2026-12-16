using System.Security.Cryptography;
using BackupHub.Application.Audit;
using BackupHub.Application.Jobs;
using BackupHub.Domain.Audit;
using BackupHub.Infrastructure.Identity;
using BackupHub.Server.Auth;
using Microsoft.AspNetCore.Identity;

namespace BackupHub.Server.Jobs;

/// <summary>
/// <c>/api/v1/repositories</c>: the restic repositories, one per agent and destination. No response carries the
/// password but the reveal, which asks the administrator's TOTP code again, counts wrong codes towards the account
/// lockout and is audited, succeeded or not (SECURITY.md S1, S5, S7).
/// </summary>
internal static class RepositoryEndpoints
{
    private const string Prefix = "/api/v1/repositories";

    public static IEndpointRouteBuilder MapRepositoryEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup(Prefix);
        group.MapGet(string.Empty, ListAsync).RequireAuthorization(AuthSetup.ReaderPolicy);
        group.MapPost("/{id:guid}/reveal", RevealAsync).RequireAuthorization(AuthSetup.AdminPolicy).RequireRateLimiting(AuthSetup.RateLimitPolicy);
        return endpoints;
    }

    private static async Task<IResult> ListAsync(Guid? agentId, IRepositories repositories, CancellationToken cancellationToken) =>
        Results.Ok(await repositories.ListAsync(agentId, cancellationToken));

    private static async Task<IResult> RevealAsync(
        Guid id,
        RevealPasswordRequest? request,
        HttpContext context,
        UserManager<ApplicationUser> userManager,
        SecondFactorVerifier verifier,
        IRepositories repositories,
        IAuditLog audit,
        CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        var user = await userManager.GetUserAsync(context.User);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        if (SecondFactorVerifier.Normalize(request?.Code) is not { } code)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["code"] = ["The authenticator code is required."] });
        }

        if (await repositories.GetAsync(id, cancellationToken) is not { } repository)
        {
            return Results.NotFound();
        }

        if (await verifier.CheckAsync(user, code) is { } reason)
        {
            await AuditRefusalAsync(audit, user.Id, repository, reason);
            return SecondFactorVerifier.Rejection(reason);
        }
        string? password;
        try
        {
            password = await repositories.RevealPasswordAsync(id, user.Id, cancellationToken);
        }
        catch (CryptographicException)
        {
            await AuditRefusalAsync(audit, user.Id, repository, "keys_unreadable");
            return Problem(StatusCodes.Status409Conflict, "password_unreadable", "The password cannot be decrypted: the server's keys were lost.");
        }

        return password is null ? Results.NotFound() : Results.Ok(new RevealPasswordResponse(password));
    }

    private static Task AuditRefusalAsync(IAuditLog audit, Guid userId, RepositoryDto repository, string reason) =>
        audit.WriteAsync(
            new AuditEvent(AuditAction.RepositoryPasswordRevealed, false)
            {
                UserId = userId,
                AgentId = repository.AgentId,
                Target = repository.Path,
                Details = new Dictionary<string, string> { ["repositoryId"] = repository.Id.ToString(), ["reason"] = reason },
            },
            CancellationToken.None);

    private static IResult Problem(int status, string code, string title) =>
        Results.Problem(statusCode: status, title: title, extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = code });
}

/// <param name="Code">The current code of the user's authenticator app (TOTP).</param>
internal sealed record RevealPasswordRequest(string? Code);

internal sealed record RevealPasswordResponse(string Password)
{
    public override string ToString() => "RevealPasswordResponse { Password = *** }";
}
