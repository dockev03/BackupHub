using BackupHub.Application.Audit;
using BackupHub.Application.Tenants;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Security;
using BackupHub.Domain.Tenants;
using BackupHub.Infrastructure.Identity;
using BackupHub.Server.Auth;
using Microsoft.AspNetCore.Identity;

namespace BackupHub.Server.Setup;

/// <summary>
/// <c>/api/v1/setup</c>: only while no user exists (404 afterwards), protected by the setup token of the logs.
/// The last call creates the administrator and opens a session limited to TOTP enrolment; the next wizard steps
/// (public URLs, brand) use the regular authenticated endpoints.
/// </summary>
internal static class SetupEndpoints
{
    private const int MaxTokenLength = 256;
    private const int MaxUserNameLength = 256;
    private const int MaxPasswordLength = 1024;

    public static IEndpointRouteBuilder MapSetupEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var setup = endpoints.MapGroup("/api/v1/setup")
            .AllowAnonymous()
            .RequireRateLimiting(AuthSetup.RateLimitPolicy)
            .AddEndpointFilter(async (context, next) =>
            {
                var service = context.HttpContext.RequestServices.GetRequiredService<SetupTokenService>();
                return await service.IsOpenAsync(context.HttpContext.RequestAborted)
                    ? await next(context)
                    : Results.Problem(statusCode: StatusCodes.Status404NotFound);
            });

        setup.MapGet("/status", () => Results.Ok(new StatusResponse(SetupRequired: true)));
        setup.MapPost("/token", VerifyTokenAsync);
        setup.MapPost("/admin", CreateAdminAsync);
        return endpoints;
    }

    public sealed record StatusResponse(bool SetupRequired);

    public sealed record TokenRequest(string? Token);

    public sealed record AdminRequest(string? Token, string? UserName, string? Password, string? DisplayName);

    private static async Task<IResult> VerifyTokenAsync(
        TokenRequest? request,
        SetupTokenService setup,
        IAuditLog audit,
        CancellationToken cancellationToken)
    {
        if (request is not { Token.Length: > 0 and <= MaxTokenLength } || !setup.Verify(request.Token))
        {
            await audit.WriteAsync(new AuditEvent(AuditAction.SetupTokenRejected, false), cancellationToken);
            return Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Invalid setup token.");
        }

        return Results.NoContent();
    }

    private static async Task<IResult> CreateAdminAsync(
        AdminRequest? request,
        HttpContext context,
        SetupTokenService setup,
        SignInManager<ApplicationUser> signInManager,
        ITenantScope tenantScope,
        IAuditLog audit,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (request is not { Token.Length: > 0 and <= MaxTokenLength } || !setup.Verify(request.Token))
        {
            await audit.WriteAsync(new AuditEvent(AuditAction.SetupTokenRejected, false), cancellationToken);
            return Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Invalid setup token.");
        }

        if (request is not { UserName.Length: > 0 and <= MaxUserNameLength, Password.Length: > 0 and <= MaxPasswordLength }
            || request.DisplayName?.Length > ApplicationUser.DisplayNameMaxLength)
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "User name and password are required.");
        }

        // The wizard creates the administrator of the default tenant, which the migrations created (ADR-0014).
        tenantScope.Enter(Tenant.DefaultId);

        return await setup.RunExclusiveAsync(async () =>
        {
            // Checked again under the lock: a concurrent request may have just completed setup.
            if (!await setup.IsOpenAsync(cancellationToken) || !setup.Verify(request.Token))
            {
                return Results.Problem(statusCode: StatusCodes.Status404NotFound);
            }

            var userManager = signInManager.UserManager;
            var user = new ApplicationUser
            {
                UserName = request.UserName.Trim(),
                DisplayName = string.IsNullOrWhiteSpace(request.DisplayName) ? null : request.DisplayName.Trim(),
                CreatedAt = timeProvider.GetUtcNow(),
            };

            var created = await userManager.CreateAsync(user, request.Password);
            if (!created.Succeeded)
            {
                // Identity error codes (PasswordTooShort, InvalidUserName...): the front translates them.
                return Results.ValidationProblem(created.Errors
                    .GroupBy(error => error.Code, StringComparer.Ordinal)
                    .ToDictionary(group => group.Key, group => group.Select(error => error.Description).ToArray(), StringComparer.Ordinal));
            }

            var role = await userManager.AddToRoleAsync(user, Roles.Admin);
            if (!role.Succeeded)
            {
                throw new InvalidOperationException("The administrator role could not be granted.");
            }

            setup.Close();
            await audit.WriteAsync(new AuditEvent(AuditAction.SetupCompleted, true) { UserId = user.Id, Target = user.UserName }, cancellationToken);

            // Password only: the session can do nothing but enrol the second factor.
            await signInManager.SignInAsync(user, isPersistent: false);
            AuthSetup.IssueXsrfToken(context, await signInManager.CreateUserPrincipalAsync(user));
            return Results.Ok(new AuthEndpoints.LoginResponse(AuthEndpoints.Statuses.TwoFactorEnrollmentRequired));
        }, cancellationToken);
    }
}
