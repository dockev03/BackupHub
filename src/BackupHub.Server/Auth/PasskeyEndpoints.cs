using System.Buffers.Text;
using System.Text.Json;
using BackupHub.Application.Audit;
using BackupHub.Application.Tenants;
using BackupHub.Domain.Audit;
using BackupHub.Infrastructure.Identity;
using BackupHub.Server.Configuration;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace BackupHub.Server.Auth;

/// <summary>
/// Passkeys (WebAuthn) as second factor (10c-1, ADR-0018): after the password, in place of the TOTP code, never in
/// place of the password. The TOTP stays enrolled; adding or removing a passkey asks for the current TOTP code.
/// </summary>
internal static class PasskeyEndpoints
{
    /// <summary>Passkeys per account.</summary>
    public const int MaxPerUser = 10;

    public const int NameMaxLength = 64;

    /// <summary>A WebAuthn answer is a few kilobytes; anything far larger is refused before parsing.</summary>
    private const int MaxCredentialJsonLength = 64 * 1024;

    private const int MaxCodeLength = 64;

    /// <summary>Sign-in step, anonymous: the pending password step names the user.</summary>
    public static RouteGroupBuilder MapPasskeySignIn(this RouteGroupBuilder signIn)
    {
        signIn.MapPost("/login/passkey/options", SignInOptionsAsync);
        signIn.MapPost("/login/passkey", SignInAsync);
        return signIn;
    }

    /// <summary>The passkeys of the signed-in user (password + second factor): any role manages its own.</summary>
    public static RouteGroupBuilder MapPasskeyManagement(this RouteGroupBuilder auth)
    {
        var passkeys = auth.MapGroup(string.Empty).RequireRateLimiting(AuthSetup.RateLimitPolicy);
        passkeys.MapGet("/passkeys", ListAsync);
        passkeys.MapPost("/passkeys/options", RegistrationOptionsAsync);
        passkeys.MapPost("/passkeys", AddAsync);
        passkeys.MapPatch("/passkeys/{passkeyId}", RenameAsync);
        passkeys.MapPost("/passkeys/{passkeyId}/remove", RemoveAsync);
        return auth;
    }

    public sealed record CredentialRequest(JsonElement? Credential);

    public sealed record AddRequest(string? Name, JsonElement? Credential);

    public sealed record RenameRequest(string? Name);

    public sealed record CodeRequest(string? Code);

    public sealed record PasskeyItem(string Id, string Name, DateTimeOffset CreatedAt, bool BackedUp);

    /// <summary><c>Available</c>: passkeys can be used from the address of this request (HTTPS and a host name).</summary>
    public sealed record PasskeyListResponse(bool Available, int Max, IReadOnlyList<PasskeyItem> Items);

    private static async Task<IResult> SignInOptionsAsync(
        HttpContext context,
        SignInManager<ApplicationUser> signInManager,
        IPasskeyHandler<ApplicationUser> handler,
        IPlatformUserDirectory directory,
        ITenantScope tenantScope,
        PasskeyState passkeyState,
        IOptions<PasskeyOptions> options,
        CancellationToken cancellationToken)
    {
        if (await PendingUserAsync(context, signInManager, directory, tenantScope, cancellationToken) is not { } user)
        {
            return Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Sign in with your password first.");
        }

        if (!PasskeyState.IsAvailable(context, options.Value))
        {
            return Unavailable();
        }

        if ((await signInManager.UserManager.GetPasskeysAsync(user)).Count == 0)
        {
            return Problem(StatusCodes.Status409Conflict, "no_passkey", "This account has no passkey.");
        }

        var result = await handler.MakeRequestOptionsAsync(user, context);
        passkeyState.Write(context, PasskeyState.SignInPurpose, user.Id, result.AssertionState);
        return Results.Text(result.RequestOptionsJson, "application/json");
    }

    private static async Task<IResult> SignInAsync(
        CredentialRequest? request,
        HttpContext context,
        SignInManager<ApplicationUser> signInManager,
        IPasskeyHandler<ApplicationUser> handler,
        IPlatformUserDirectory directory,
        ITenantScope tenantScope,
        PasskeyState passkeyState,
        IAuditLog audit,
        CancellationToken cancellationToken)
    {
        if (CredentialJson(request?.Credential) is not { } credential)
        {
            return Problem(StatusCodes.Status400BadRequest, "credential_required", "A passkey answer is required.");
        }

        if (await PendingUserAsync(context, signInManager, directory, tenantScope, cancellationToken) is not { } user)
        {
            return Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Sign in with your password first.");
        }

        var userManager = signInManager.UserManager;
        if (!passkeyState.TryConsume(context, PasskeyState.SignInPurpose, user.Id, out var state))
        {
            return StateInvalid();
        }

        if (await userManager.IsLockedOutAsync(user))
        {
            return await AuthEndpoints.FailedSignInAsync(SignInResult.LockedOut, user, user.UserName, "passkey", audit, cancellationToken);
        }

        PasskeyAssertionResult<ApplicationUser> result;
        try
        {
            result = await handler.PerformAssertionAsync(new PasskeyAssertionContext
            {
                CredentialJson = credential,
                AssertionState = state,
                HttpContext = context,
            });
        }
        catch (Exception ex) when (ex is PasskeyException or JsonException or FormatException)
        {
            result = PasskeyAssertionResult.Fail<ApplicationUser>(new PasskeyException("The passkey answer is malformed."));
        }

        // The key must belong to the account of the password step, whatever the handler found.
        if (!result.Succeeded || result.User?.Id != user.Id)
        {
            // Counted like a wrong TOTP code (S1).
            await userManager.AccessFailedAsync(user);
            var failure = await userManager.IsLockedOutAsync(user) ? SignInResult.LockedOut : SignInResult.Failed;
            return await AuthEndpoints.FailedSignInAsync(failure, user, user.UserName, "passkey", audit, cancellationToken);
        }

        // Stores the new signature counter.
        await userManager.AddOrUpdatePasskeyAsync(user, result.Passkey);
        await userManager.ResetAccessFailedCountAsync(user);
        await signInManager.SignInWithSecondFactorAsync(user);
        await context.SignOutAsync(IdentityConstants.TwoFactorUserIdScheme);

        user.LastLoginAt = DateTimeOffset.UtcNow;
        await userManager.UpdateAsync(user);
        await audit.WriteAsync(new AuditEvent(AuditAction.LoginSucceeded, true)
        {
            UserId = user.Id,
            Target = user.UserName,
            Details = new Dictionary<string, string> { ["method"] = "passkey" },
        }, cancellationToken);
        AuthSetup.IssueXsrfToken(context, await AuthEndpoints.CreateFullPrincipalAsync(signInManager, user));
        return Results.Ok(new AuthEndpoints.LoginResponse(AuthEndpoints.Statuses.SignedIn));
    }

    private static async Task<IResult> ListAsync(HttpContext context, UserManager<ApplicationUser> userManager, IOptions<PasskeyOptions> options)
    {
        if (await userManager.GetUserAsync(context.User) is not { } user)
        {
            return Results.Unauthorized();
        }

        var items = (await userManager.GetPasskeysAsync(user))
            .OrderBy(p => p.CreatedAt)
            .Select(ToItem)
            .ToList();
        return Results.Ok(new PasskeyListResponse(PasskeyState.IsAvailable(context, options.Value), MaxPerUser, items));
    }

    private static async Task<IResult> RegistrationOptionsAsync(
        CodeRequest? request,
        HttpContext context,
        UserManager<ApplicationUser> userManager,
        IPasskeyHandler<ApplicationUser> handler,
        PasskeyState passkeyState,
        IOptions<PasskeyOptions> options,
        IAuditLog audit,
        CancellationToken cancellationToken)
    {
        if (await userManager.GetUserAsync(context.User) is not { } user)
        {
            return Results.Unauthorized();
        }

        if (!PasskeyState.IsAvailable(context, options.Value))
        {
            return Unavailable();
        }

        if (await CheckCodeAsync(userManager, user, request?.Code) is { } refusal)
        {
            await AuditAsync(audit, AuditAction.PasskeyAdded, false, user, "reason", refusal.Reason, cancellationToken);
            return refusal.Result;
        }

        if ((await userManager.GetPasskeysAsync(user)).Count >= MaxPerUser)
        {
            return LimitReached();
        }

        var result = await handler.MakeCreationOptionsAsync(
            new PasskeyUserEntity
            {
                Id = await userManager.GetUserIdAsync(user),
                Name = user.UserName!,
                DisplayName = string.IsNullOrWhiteSpace(user.DisplayName) ? user.UserName! : user.DisplayName,
            },
            context);
        passkeyState.Write(context, PasskeyState.RegistrationPurpose, user.Id, result.AttestationState);
        return Results.Text(result.CreationOptionsJson, "application/json");
    }

    private static async Task<IResult> AddAsync(
        AddRequest? request,
        HttpContext context,
        SignInManager<ApplicationUser> signInManager,
        IPasskeyHandler<ApplicationUser> handler,
        PasskeyState passkeyState,
        IAuditLog audit,
        CancellationToken cancellationToken)
    {
        var userManager = signInManager.UserManager;
        if (await userManager.GetUserAsync(context.User) is not { } user)
        {
            return Results.Unauthorized();
        }

        if (NormalizeName(request?.Name) is not { } name)
        {
            return InvalidName();
        }

        if (CredentialJson(request?.Credential) is not { } credential)
        {
            return Problem(StatusCodes.Status400BadRequest, "credential_required", "A passkey answer is required.");
        }

        // The TOTP code was checked when these options were issued, for this user only.
        if (!passkeyState.TryConsume(context, PasskeyState.RegistrationPurpose, user.Id, out var state))
        {
            return StateInvalid();
        }

        PasskeyAttestationResult result;
        try
        {
            result = await handler.PerformAttestationAsync(new PasskeyAttestationContext
            {
                CredentialJson = credential,
                AttestationState = state,
                HttpContext = context,
            });
        }
        catch (Exception ex) when (ex is PasskeyException or JsonException or FormatException)
        {
            result = PasskeyAttestationResult.Fail(new PasskeyException("The passkey answer is malformed."));
        }

        var userId = await userManager.GetUserIdAsync(user);
        if (!result.Succeeded || result.UserEntity?.Id != userId)
        {
            await AuditAsync(audit, AuditAction.PasskeyAdded, false, user, "reason", "invalid_credential", cancellationToken);
            return Problem(StatusCodes.Status400BadRequest, "invalid_credential", "The passkey could not be verified.");
        }

        if ((await userManager.GetPasskeysAsync(user)).Count >= MaxPerUser)
        {
            return LimitReached();
        }

        if (await userManager.GetPasskeyAsync(user, result.Passkey.CredentialId) is not null
            || await userManager.FindByPasskeyIdAsync(result.Passkey.CredentialId) is not null)
        {
            return Problem(StatusCodes.Status409Conflict, "passkey_exists", "This passkey is already registered.");
        }

        result.Passkey.Name = name;
        var stored = await userManager.AddOrUpdatePasskeyAsync(user, result.Passkey);
        if (!stored.Succeeded)
        {
            return Problem(StatusCodes.Status409Conflict, "passkey_exists", "This passkey is already registered.");
        }

        await EndOtherSessionsAsync(context, signInManager, user);
        await AuditAsync(audit, AuditAction.PasskeyAdded, true, user, "name", name, cancellationToken);
        return Results.Created((Uri?)null, ToItem(result.Passkey));
    }

    private static async Task<IResult> RenameAsync(
        string passkeyId,
        RenameRequest? request,
        HttpContext context,
        UserManager<ApplicationUser> userManager)
    {
        if (await userManager.GetUserAsync(context.User) is not { } user)
        {
            return Results.Unauthorized();
        }

        if (NormalizeName(request?.Name) is not { } name)
        {
            return InvalidName();
        }

        if (DecodeId(passkeyId) is not { } id || await userManager.GetPasskeyAsync(user, id) is not { } passkey)
        {
            return Results.NotFound();
        }

        passkey.Name = name;
        await userManager.AddOrUpdatePasskeyAsync(user, passkey);
        return Results.Ok(ToItem(passkey));
    }

    private static async Task<IResult> RemoveAsync(
        string passkeyId,
        CodeRequest? request,
        HttpContext context,
        SignInManager<ApplicationUser> signInManager,
        IAuditLog audit,
        CancellationToken cancellationToken)
    {
        var userManager = signInManager.UserManager;
        if (await userManager.GetUserAsync(context.User) is not { } user)
        {
            return Results.Unauthorized();
        }

        if (DecodeId(passkeyId) is not { } id || await userManager.GetPasskeyAsync(user, id) is not { } passkey)
        {
            return Results.NotFound();
        }

        if (await CheckCodeAsync(userManager, user, request?.Code) is { } refusal)
        {
            await AuditAsync(audit, AuditAction.PasskeyRemoved, false, user, "reason", refusal.Reason, cancellationToken);
            return refusal.Result;
        }

        await userManager.RemovePasskeyAsync(user, id);
        await EndOtherSessionsAsync(context, signInManager, user);
        await AuditAsync(audit, AuditAction.PasskeyRemoved, true, user, "name", passkey.Name ?? string.Empty, cancellationToken);
        return Results.NoContent();
    }

    /// <summary>The user of the pending password step, in its tenant (S19); null without one.</summary>
    private static async Task<ApplicationUser?> PendingUserAsync(
        HttpContext context,
        SignInManager<ApplicationUser> signInManager,
        IPlatformUserDirectory directory,
        ITenantScope tenantScope,
        CancellationToken cancellationToken) =>
        await AuthEndpoints.EnterTwoFactorTenantAsync(context, directory, tenantScope, cancellationToken)
            ? await signInManager.GetTwoFactorAuthenticationUserAsync()
            : null;

    /// <summary>The current TOTP code; a wrong code counts towards the lockout (S1). Null when accepted.</summary>
    private static async Task<(IResult Result, string Reason)?> CheckCodeAsync(UserManager<ApplicationUser> userManager, ApplicationUser user, string? code)
    {
        if (code is not { Length: > 0 and <= MaxCodeLength })
        {
            return (Problem(StatusCodes.Status400BadRequest, "code_required", "The current authenticator code is required."), "code_required");
        }

        if (await userManager.IsLockedOutAsync(user))
        {
            return (Problem(StatusCodes.Status403Forbidden, "locked_out", "The account is locked: try again later."), "locked_out");
        }

        var valid = user.TwoFactorEnabled
            && await userManager.VerifyTwoFactorTokenAsync(user, userManager.Options.Tokens.AuthenticatorTokenProvider, AuthEndpoints.NormalizeTotp(code));
        if (!valid)
        {
            await userManager.AccessFailedAsync(user);
            return (Problem(StatusCodes.Status400BadRequest, "invalid_code", "Invalid code."), "invalid_code");
        }

        await userManager.ResetAccessFailedCountAsync(user);
        return null;
    }

    /// <summary>A second-factor change ends every other session of the account (S1); this one is kept.</summary>
    private static async Task EndOtherSessionsAsync(HttpContext context, SignInManager<ApplicationUser> signInManager, ApplicationUser user)
    {
        await signInManager.UserManager.UpdateSecurityStampAsync(user);
        await signInManager.RefreshSignInAsync(user);
        AuthSetup.IssueXsrfToken(context, await AuthEndpoints.CreateFullPrincipalAsync(signInManager, user));
    }

    private static Task AuditAsync(IAuditLog audit, AuditAction action, bool success, ApplicationUser user, string key, string value, CancellationToken cancellationToken) =>
        audit.WriteAsync(new AuditEvent(action, success)
        {
            UserId = user.Id,
            Target = user.UserName,
            Details = new Dictionary<string, string> { [key] = value },
        }, cancellationToken);

    private static string? CredentialJson(JsonElement? credential) =>
        credential is { ValueKind: JsonValueKind.Object } element && element.GetRawText() is { Length: <= MaxCredentialJsonLength } json
            ? json
            : null;

    private static string? NormalizeName(string? name)
    {
        var trimmed = name?.Trim();
        return trimmed is { Length: > 0 and <= NameMaxLength } && !trimmed.Any(char.IsControl) ? trimmed : null;
    }

    private static byte[]? DecodeId(string passkeyId)
    {
        if (passkeyId.Length is 0 or > 1400)
        {
            return null;
        }

        try
        {
            return Base64Url.DecodeFromChars(passkeyId);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static PasskeyItem ToItem(UserPasskeyInfo passkey) =>
        new(Base64Url.EncodeToString(passkey.CredentialId), passkey.Name ?? string.Empty, passkey.CreatedAt, passkey.IsBackedUp);

    private static IResult Unavailable() =>
        Problem(StatusCodes.Status409Conflict, "passkeys_unavailable", "Passkeys need HTTPS and a host name (not an IP address).");

    private static IResult StateInvalid() =>
        Problem(StatusCodes.Status400BadRequest, "passkey_state_invalid", "The passkey request expired or was already used: start again.");

    private static IResult LimitReached() =>
        Problem(StatusCodes.Status409Conflict, "passkey_limit", $"An account holds at most {MaxPerUser} passkeys.");

    private static IResult InvalidName() =>
        Problem(StatusCodes.Status400BadRequest, "invalid_name", $"A name of 1 to {NameMaxLength} characters is required.");

    private static IResult Problem(int status, string code, string title) =>
        Results.Problem(statusCode: status, title: title, extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = code });
}
