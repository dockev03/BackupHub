using BackupHub.Application.Audit;
using BackupHub.Application.Tenants;
using BackupHub.Domain.Audit;
using BackupHub.Infrastructure.Identity;
using BackupHub.Server.Auth;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace BackupHub.Server.Users;

/// <summary>
/// <c>/api/v1/activation</c> (10c-2): the person who received an activation link chooses the password of their
/// account, then is signed in for the second-factor enrolment only (S1). Anonymous, rate limited per IP, anti-forgery
/// checked. An unknown, used, expired link, or one of a disabled account, gets the same 404.
/// </summary>
internal static class ActivationEndpoints
{
    private const int MaxPasswordLength = 1024;

    public static IEndpointRouteBuilder MapActivationEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/v1/activation/check", CheckAsync).AllowAnonymous().RequireRateLimiting(AuthSetup.RateLimitPolicy);
        endpoints.MapPost("/api/v1/activation", ActivateAsync).AllowAnonymous().RequireRateLimiting(AuthSetup.RateLimitPolicy);
        return endpoints;
    }

    private static async Task<IResult> CheckAsync(
        ActivationCheckRequest? request,
        IPlatformUserDirectory directory,
        ITenantScope tenantScope,
        UserManager<ApplicationUser> userManager,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var (user, _) = await FindAsync(request?.Token, directory, tenantScope, userManager, time, cancellationToken);
        return user is null ? InvalidLink() : Results.Ok(new ActivationCheckResponse(user.UserName!, user.DisplayName));
    }

    private static async Task<IResult> ActivateAsync(
        ActivationRequest? request,
        HttpContext context,
        IPlatformUserDirectory directory,
        ITenantScope tenantScope,
        SignInManager<ApplicationUser> signInManager,
        IAuditLog audit,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (request?.Password is not { Length: > 0 and <= MaxPasswordLength } password)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["password"] = ["A password is required."] });
        }

        var userManager = signInManager.UserManager;
        var (user, reason) = await FindAsync(request.Token, directory, tenantScope, userManager, time, cancellationToken);
        if (user is null)
        {
            if (reason is not null)
            {
                // A known link that cannot be used any more (expired, disabled account): worth a trace; unknown links are not.
                await audit.WriteAsync(new AuditEvent(AuditAction.UserActivated, false) { Details = new Dictionary<string, string> { ["reason"] = reason } }, cancellationToken);
            }

            return InvalidLink();
        }

        var added = await userManager.AddPasswordAsync(user, password);
        if (!added.Succeeded)
        {
            // Identity error codes (PasswordTooShort...): the front translates them. The link stays usable.
            return Results.ValidationProblem(added.Errors
                .GroupBy(error => error.Code, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Select(error => error.Description).ToArray(), StringComparer.Ordinal));
        }

        ActivationLinks.Clear(user);
        await userManager.UpdateSecurityStampAsync(user);
        await audit.WriteAsync(new AuditEvent(AuditAction.UserActivated, true) { UserId = user.Id, Target = user.UserName }, cancellationToken);

        // Password only: the session can do nothing but enrol the second factor, as after the first-start wizard.
        await signInManager.SignInAsync(user, isPersistent: false);
        AuthSetup.IssueXsrfToken(context, await signInManager.CreateUserPrincipalAsync(user));
        return Results.Ok(new AuthEndpoints.LoginResponse(AuthEndpoints.Statuses.TwoFactorEnrollmentRequired));
    }

    /// <summary>The account of a usable link, or null with the reason of a known but unusable one.</summary>
    private static async Task<(ApplicationUser? User, string? Reason)> FindAsync(
        string? token,
        IPlatformUserDirectory directory,
        ITenantScope tenantScope,
        UserManager<ApplicationUser> userManager,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (!ActivationLinks.IsWellFormed(token))
        {
            return (null, null);
        }

        // Nobody is signed in: the tenant is the one of the account holding the link, then every query is filtered (S19).
        var hash = ActivationLinks.Hash(token!);
        if (await directory.ResolveTenantByActivationTokenHashAsync(hash, cancellationToken) is not { } tenantId)
        {
            return (null, null);
        }

        tenantScope.Enter(tenantId);
        var user = await userManager.Users.FirstOrDefaultAsync(u => u.ActivationTokenHash == hash, cancellationToken);
        if (user is null)
        {
            return (null, null);
        }

        if (user.ActivationExpiresAt is not { } expiresAt || expiresAt <= time.GetUtcNow())
        {
            return (null, "expired");
        }

        if (user.DisabledAt is not null)
        {
            return (null, "disabled");
        }

        return user.PasswordHash is null ? (user, null) : (null, "not_pending");
    }

    private static IResult InvalidLink() =>
        Results.Problem(
            statusCode: StatusCodes.Status404NotFound,
            title: "This activation link is invalid or expired.",
            extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = "invalid_link" });
}

internal sealed record ActivationCheckRequest(string? Token);

internal sealed record ActivationCheckResponse(string UserName, string? DisplayName);

/// <param name="Password">Never logged nor stored in clear.</param>
internal sealed record ActivationRequest(string? Token, string? Password)
{
    public override string ToString() => "ActivationRequest { Token = ***, Password = *** }";
}
