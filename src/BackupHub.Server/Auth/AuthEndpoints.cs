using System.Security.Claims;
using BackupHub.Application.Audit;
using BackupHub.Application.Branding;
using BackupHub.Application.Tenants;
using BackupHub.Domain.Audit;
using BackupHub.Infrastructure.Identity;
using BackupHub.Server.Configuration;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace BackupHub.Server.Auth;

/// <summary><c>/api/v1/auth</c>: sign-in with password + TOTP, recovery codes, TOTP enrolment (S1).</summary>
internal static class AuthEndpoints
{
    public const int RecoveryCodeCount = 10;
    private const int MaxUserNameLength = 256;
    private const int MaxPasswordLength = 1024;
    private const int MaxCodeLength = 64;

    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var auth = endpoints.MapGroup("/api/v1/auth");

        auth.MapGet("/antiforgery", (HttpContext context) =>
        {
            AuthSetup.IssueXsrfToken(context);
            return Results.NoContent();
        }).AllowAnonymous();

        // Sign-in steps: anonymous, rate limited per IP, anti-forgery checked like every mutating request.
        var signIn = auth.MapGroup(string.Empty).AllowAnonymous().RequireRateLimiting(AuthSetup.RateLimitPolicy);
        signIn.MapPost("/login", LoginAsync);
        signIn.MapPost("/login/2fa", LoginTwoFactorAsync);
        signIn.MapPost("/login/recovery", LoginRecoveryAsync);
        signIn.MapPasskeySignIn();

        auth.MapPost("/logout", LogoutAsync).AllowAnonymous();
        auth.MapGet("/me", MeAsync).RequireAuthorization(AuthSetup.TwoFactorEnrollmentPolicy);

        var twoFactor = auth.MapGroup("/2fa").RequireRateLimiting(AuthSetup.RateLimitPolicy);
        twoFactor.MapPost("/setup", SetupTwoFactorAsync).RequireAuthorization(AuthSetup.TwoFactorEnrollmentPolicy);
        twoFactor.MapPost("/verify", VerifyTwoFactorAsync).RequireAuthorization(AuthSetup.TwoFactorEnrollmentPolicy);
        // Fully authenticated users only (fallback policy): any role manages its own codes.
        twoFactor.MapPost("/recovery-codes", RegenerateRecoveryCodesAsync);

        auth.MapPasskeyManagement();

        return endpoints;
    }

    public sealed record LoginRequest(string? UserName, string? Password);

    public sealed record CodeRequest(string? Code);

    /// <summary>
    /// <c>twoFactorRequired</c>, <c>twoFactorEnrollmentRequired</c> or <c>signedIn</c>. <c>Passkey</c>: with
    /// <c>twoFactorRequired</c>, the account has a passkey usable from this address (10c-1).
    /// </summary>
    public sealed record LoginResponse(string Status, bool Passkey = false);

    public sealed record MeResponse(Guid Id, string UserName, string? DisplayName, IReadOnlyList<string> Roles, bool TwoFactorEnabled, bool SecondFactorVerified, bool InsecureHttp);

    public sealed record TwoFactorSetupResponse(string SharedKey, string AuthenticatorUri);

    public sealed record RecoveryCodesResponse(IReadOnlyList<string> RecoveryCodes);

    internal static class Statuses
    {
        public const string TwoFactorRequired = "twoFactorRequired";
        public const string TwoFactorEnrollmentRequired = "twoFactorEnrollmentRequired";
        public const string SignedIn = "signedIn";
    }

    private static async Task<IResult> LoginAsync(
        LoginRequest? request,
        HttpContext context,
        SignInManager<ApplicationUser> signInManager,
        IPlatformUserDirectory directory,
        ITenantScope tenantScope,
        IAuditLog audit,
        IOptions<PasskeyOptions> passkeyOptions,
        CancellationToken cancellationToken)
    {
        if (request is not { UserName.Length: > 0 and <= MaxUserNameLength, Password.Length: > 0 and <= MaxPasswordLength })
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "User name and password are required.");
        }

        // Nobody is signed in yet: the tenant is the one of the account that is found, then every query is filtered.
        ApplicationUser? user = null;
        if (await directory.ResolveTenantByUserNameAsync(request.UserName, cancellationToken) is { } tenantId)
        {
            tenantScope.Enter(tenantId);
            user = await signInManager.UserManager.FindByNameAsync(request.UserName);
        }

        var result = user is null
            ? SignInResult.Failed
            : await signInManager.PasswordSignInAsync(user, request.Password, isPersistent: false, lockoutOnFailure: true);

        if (result.RequiresTwoFactor)
        {
            var passkey = PasskeyState.IsAvailable(context, passkeyOptions.Value)
                && (await signInManager.UserManager.GetPasskeysAsync(user!)).Count > 0;
            return Results.Ok(new LoginResponse(Statuses.TwoFactorRequired, passkey));
        }

        if (result.Succeeded)
        {
            // Only possible for an account without second factor: the session is limited to enrolment.
            await audit.WriteAsync(new AuditEvent(AuditAction.LoginSucceeded, true)
            {
                UserId = user!.Id,
                Target = user.UserName,
                Details = new Dictionary<string, string> { ["method"] = "password", ["next"] = "twoFactorEnrollment" },
            }, cancellationToken);
            AuthSetup.IssueXsrfToken(context, await signInManager.CreateUserPrincipalAsync(user));
            return Results.Ok(new LoginResponse(Statuses.TwoFactorEnrollmentRequired));
        }

        if (result.IsNotAllowed && user is { DisabledAt: not null })
        {
            return await DisabledSignInAsync(signInManager.UserManager, user, request.Password, audit, cancellationToken);
        }

        return await FailedSignInAsync(result, user, request.UserName, "password", audit, cancellationToken);
    }

    /// <summary>
    /// A disabled account (10c-2): only the right password learns that it is disabled, so that the answer reveals
    /// nothing to whoever guesses; a wrong password still counts towards the lockout.
    /// </summary>
    private static async Task<IResult> DisabledSignInAsync(
        UserManager<ApplicationUser> userManager,
        ApplicationUser user,
        string password,
        IAuditLog audit,
        CancellationToken cancellationToken)
    {
        if (await userManager.IsLockedOutAsync(user))
        {
            return await FailedSignInAsync(SignInResult.LockedOut, user, user.UserName, "password", audit, cancellationToken);
        }

        if (!await userManager.CheckPasswordAsync(user, password))
        {
            await userManager.AccessFailedAsync(user);
            return await FailedSignInAsync(SignInResult.Failed, user, user.UserName, "password", audit, cancellationToken);
        }

        await audit.WriteAsync(new AuditEvent(AuditAction.LoginFailed, false)
        {
            UserId = user.Id,
            Target = user.UserName,
            Details = new Dictionary<string, string> { ["stage"] = "password", ["reason"] = "account_disabled" },
        }, cancellationToken);
        return Results.Problem(
            statusCode: StatusCodes.Status403Forbidden,
            title: "This account is disabled.",
            extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = "account_disabled" });
    }

    private static Task<IResult> LoginTwoFactorAsync(
        CodeRequest? request,
        HttpContext context,
        SignInManager<ApplicationUser> signInManager,
        IPlatformUserDirectory directory,
        ITenantScope tenantScope,
        IAuditLog audit,
        CancellationToken cancellationToken) =>
        SecondFactorAsync(request, context, signInManager, directory, tenantScope, audit, "totp",
            code => signInManager.TwoFactorAuthenticatorSignInAsync(NormalizeTotp(code), isPersistent: false, rememberClient: false),
            cancellationToken);

    private static Task<IResult> LoginRecoveryAsync(
        CodeRequest? request,
        HttpContext context,
        SignInManager<ApplicationUser> signInManager,
        IPlatformUserDirectory directory,
        ITenantScope tenantScope,
        IAuditLog audit,
        CancellationToken cancellationToken) =>
        SecondFactorAsync(request, context, signInManager, directory, tenantScope, audit, "recovery-code",
            code => RecoveryCodeSignInAsync(signInManager, code),
            cancellationToken);

    /// <summary>
    /// Identity neither checks the lockout nor counts failures for recovery codes: both are added here, so a locked
    /// account stays locked whatever the second factor used (S1).
    /// </summary>
    private static async Task<SignInResult> RecoveryCodeSignInAsync(SignInManager<ApplicationUser> signInManager, string code)
    {
        var userManager = signInManager.UserManager;
        var user = await signInManager.GetTwoFactorAuthenticationUserAsync();
        if (user is null)
        {
            return SignInResult.Failed;
        }

        if (await userManager.IsLockedOutAsync(user))
        {
            return SignInResult.LockedOut;
        }

        var result = await signInManager.TwoFactorRecoveryCodeSignInAsync(code);
        if (result.Succeeded)
        {
            await userManager.ResetAccessFailedCountAsync(user);
            return result;
        }

        await userManager.AccessFailedAsync(user);
        return await userManager.IsLockedOutAsync(user) ? SignInResult.LockedOut : result;
    }

    private static async Task<IResult> SecondFactorAsync(
        CodeRequest? request,
        HttpContext context,
        SignInManager<ApplicationUser> signInManager,
        IPlatformUserDirectory directory,
        ITenantScope tenantScope,
        IAuditLog audit,
        string method,
        Func<string, Task<SignInResult>> signIn,
        CancellationToken cancellationToken)
    {
        if (request is not { Code.Length: > 0 and <= MaxCodeLength })
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "A code is required.");
        }

        var user = await EnterTwoFactorTenantAsync(context, directory, tenantScope, cancellationToken)
            ? await signInManager.GetTwoFactorAuthenticationUserAsync()
            : null;
        if (user is null || !await signInManager.CanSignInAsync(user))
        {
            // No pending password step (or it expired), or the account was disabled since (10c-2): every second
            // step is refused here, recovery codes included, which Identity itself does not check.
            return Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Sign in with your password first.");
        }

        var result = await signIn(request.Code);
        if (result.Succeeded)
        {
            user.LastLoginAt = DateTimeOffset.UtcNow;
            await signInManager.UserManager.UpdateAsync(user);
            await audit.WriteAsync(new AuditEvent(AuditAction.LoginSucceeded, true)
            {
                UserId = user.Id,
                Target = user.UserName,
                Details = new Dictionary<string, string> { ["method"] = method },
            }, cancellationToken);
            AuthSetup.IssueXsrfToken(context, await CreateFullPrincipalAsync(signInManager, user));
            return Results.Ok(new LoginResponse(Statuses.SignedIn));
        }

        return await FailedSignInAsync(result, user, user.UserName, method, audit, cancellationToken);
    }

    /// <summary>Takes the tenant from the account named by the pending password step (its cookie is protected).</summary>
    internal static async Task<bool> EnterTwoFactorTenantAsync(
        HttpContext context,
        IPlatformUserDirectory directory,
        ITenantScope tenantScope,
        CancellationToken cancellationToken)
    {
        var pending = await context.AuthenticateAsync(IdentityConstants.TwoFactorUserIdScheme);
        if (!pending.Succeeded || !Guid.TryParse(pending.Principal?.FindFirstValue(ClaimTypes.Name), out var userId))
        {
            return false;
        }

        if (await directory.ResolveTenantByUserIdAsync(userId, cancellationToken) is not { } tenantId)
        {
            return false;
        }

        tenantScope.Enter(tenantId);
        return true;
    }

    internal static async Task<IResult> FailedSignInAsync(
        SignInResult result,
        ApplicationUser? user,
        string? target,
        string stage,
        IAuditLog audit,
        CancellationToken cancellationToken)
    {
        if (result.IsLockedOut)
        {
            await audit.WriteAsync(new AuditEvent(AuditAction.LoginLockedOut, false)
            {
                UserId = user?.Id,
                Target = target,
                Details = new Dictionary<string, string> { ["stage"] = stage },
            }, cancellationToken);
            return Results.Problem(statusCode: StatusCodes.Status423Locked, title: "Account temporarily locked.");
        }

        await audit.WriteAsync(new AuditEvent(AuditAction.LoginFailed, false)
        {
            UserId = user?.Id,
            Target = target,
            Details = new Dictionary<string, string> { ["stage"] = stage },
        }, cancellationToken);
        // Same answer for an unknown user and a wrong password.
        return Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Invalid credentials.");
    }

    private static async Task<IResult> LogoutAsync(
        HttpContext context,
        SignInManager<ApplicationUser> signInManager,
        IAuditLog audit,
        CancellationToken cancellationToken)
    {
        var user = await signInManager.UserManager.GetUserAsync(context.User);
        if (user is not null)
        {
            // A new security stamp invalidates every session of the account, not only this cookie (S1).
            await signInManager.UserManager.UpdateSecurityStampAsync(user);
            await audit.WriteAsync(new AuditEvent(AuditAction.Logout, true) { UserId = user.Id, Target = user.UserName }, cancellationToken);
        }

        await signInManager.SignOutAsync();
        AuthSetup.IssueXsrfToken(context, new ClaimsPrincipal(new ClaimsIdentity()));
        return Results.NoContent();
    }

    private static async Task<IResult> MeAsync(HttpContext context, UserManager<ApplicationUser> userManager, IOptions<UiOptions> ui)
    {
        var user = await userManager.GetUserAsync(context.User);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        var roles = await userManager.GetRolesAsync(user);
        return Results.Ok(new MeResponse(
            user.Id,
            user.UserName!,
            user.DisplayName,
            roles.Order(StringComparer.Ordinal).ToList(),
            user.TwoFactorEnabled,
            context.User.HasClaim(AuthSetup.MfaClaimType, AuthSetup.MfaClaimValue),
            // Plain HTTP mode (S18): the front shows a warning banner.
            ui.Value.AllowInsecureHttp));
    }

    private static async Task<IResult> SetupTwoFactorAsync(
        HttpContext context,
        SignInManager<ApplicationUser> signInManager,
        IBrandProvider brand,
        CancellationToken cancellationToken)
    {
        var userManager = signInManager.UserManager;
        var user = await userManager.GetUserAsync(context.User);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        if (user.TwoFactorEnabled)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Two-factor authentication is already enabled.");
        }

        // A fresh key on every call: a key shown earlier (abandoned enrolment) never becomes valid.
        await userManager.ResetAuthenticatorKeyAsync(user);
        // The reset changed the security stamp: keep this session.
        await signInManager.RefreshSignInAsync(user);
        var key = await userManager.GetAuthenticatorKeyAsync(user)
            ?? throw new InvalidOperationException("Authenticator key was not generated.");

        // Issuer shown in the authenticator app: the product name of the brand. A colon separates issuer and account
        // in an otpauth label, so it is dropped.
        var issuer = (await brand.GetAsync(cancellationToken)).Brand.ProductName.Replace(":", string.Empty, StringComparison.Ordinal).Trim();
        if (issuer.Length == 0)
        {
            issuer = context.Request.Host.Host;
        }

        var label = Uri.EscapeDataString($"{issuer}:{user.UserName}");
        var uri = $"otpauth://totp/{label}?secret={key}&issuer={Uri.EscapeDataString(issuer)}&digits=6&period=30";
        return Results.Ok(new TwoFactorSetupResponse(key, uri));
    }

    private static async Task<IResult> VerifyTwoFactorAsync(
        CodeRequest? request,
        HttpContext context,
        SignInManager<ApplicationUser> signInManager,
        IAuditLog audit,
        CancellationToken cancellationToken)
    {
        if (request is not { Code.Length: > 0 and <= MaxCodeLength })
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "A code is required.");
        }

        var userManager = signInManager.UserManager;
        var user = await userManager.GetUserAsync(context.User);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        if (user.TwoFactorEnabled)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Two-factor authentication is already enabled.");
        }

        var valid = await userManager.GetAuthenticatorKeyAsync(user) is not null
            && await userManager.VerifyTwoFactorTokenAsync(user, userManager.Options.Tokens.AuthenticatorTokenProvider, NormalizeTotp(request.Code));
        if (!valid)
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid code.");
        }

        await userManager.SetTwoFactorEnabledAsync(user, true);
        var codes = await userManager.GenerateNewTwoFactorRecoveryCodesAsync(user, RecoveryCodeCount) ?? [];
        await audit.WriteAsync(new AuditEvent(AuditAction.TwoFactorEnabled, true) { UserId = user.Id, Target = user.UserName }, cancellationToken);

        // The authenticator code was just checked: this session now counts as fully authenticated.
        await signInManager.SignInWithSecondFactorAsync(user);
        AuthSetup.IssueXsrfToken(context, await CreateFullPrincipalAsync(signInManager, user));
        return Results.Ok(new RecoveryCodesResponse(codes.ToList()));
    }

    private static async Task<IResult> RegenerateRecoveryCodesAsync(
        HttpContext context,
        UserManager<ApplicationUser> userManager,
        IAuditLog audit,
        CancellationToken cancellationToken)
    {
        var user = await userManager.GetUserAsync(context.User);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        var codes = await userManager.GenerateNewTwoFactorRecoveryCodesAsync(user, RecoveryCodeCount) ?? [];
        await audit.WriteAsync(new AuditEvent(AuditAction.RecoveryCodesRegenerated, true) { UserId = user.Id, Target = user.UserName }, cancellationToken);
        return Results.Ok(new RecoveryCodesResponse(codes.ToList()));
    }

    internal static async Task<ClaimsPrincipal> CreateFullPrincipalAsync(SignInManager<ApplicationUser> signInManager, ApplicationUser user)
    {
        var principal = await signInManager.CreateUserPrincipalAsync(user);
        ((ClaimsIdentity)principal.Identity!).AddClaim(new Claim(AuthSetup.MfaClaimType, AuthSetup.MfaClaimValue));
        return principal;
    }

    /// <summary>Authenticator apps show codes as "123 456".</summary>
    internal static string NormalizeTotp(string code) => code.Replace(" ", string.Empty, StringComparison.Ordinal).Replace("-", string.Empty, StringComparison.Ordinal);
}
