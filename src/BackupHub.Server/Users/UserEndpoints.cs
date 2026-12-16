using BackupHub.Application.Audit;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Security;
using BackupHub.Infrastructure.Identity;
using BackupHub.Server.Auth;
using BackupHub.Server.Configuration;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace BackupHub.Server.Users;

/// <summary>
/// <c>/api/v1/users</c> (10c-2, SECURITY.md S1): accounts of the tenant, managed by administrators. Every change asks
/// the administrator's current TOTP code (a wrong code counts towards the lockout) and is audited, accepted or not.
/// An administrator never acts on their own account here, so the tenant always keeps the active administrator doing
/// it. New accounts and second-factor resets get an activation link, shown once: the person chooses the password,
/// then enrols a second factor; the administrator never knows the password.
/// </summary>
internal static class UserEndpoints
{
    private const int MaxUserNameLength = 256;

    public static IEndpointRouteBuilder MapUserEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var users = endpoints.MapGroup("/api/v1/users").RequireAuthorization(AuthSetup.AdminPolicy);
        users.MapGet(string.Empty, ListAsync);

        var changes = users.MapGroup(string.Empty).RequireRateLimiting(AuthSetup.RateLimitPolicy);
        changes.MapPost(string.Empty, CreateAsync);
        changes.MapPut("/{id:guid}/role", ChangeRoleAsync);
        changes.MapPost("/{id:guid}/disable", (Guid id, CodeApiRequest? request, HttpContext context, UserManager<ApplicationUser> userManager, SecondFactorVerifier verifier, IAuditLog audit, TimeProvider time) =>
            SetDisabledAsync(id, disable: true, request, context, userManager, verifier, audit, time));
        changes.MapPost("/{id:guid}/enable", (Guid id, CodeApiRequest? request, HttpContext context, UserManager<ApplicationUser> userManager, SecondFactorVerifier verifier, IAuditLog audit, TimeProvider time) =>
            SetDisabledAsync(id, disable: false, request, context, userManager, verifier, audit, time));
        changes.MapPost("/{id:guid}/reset-2fa", ResetTwoFactorAsync);
        changes.MapPost("/{id:guid}/activation", RenewActivationAsync);
        return endpoints;
    }

    private static async Task<IResult> ListAsync(HttpContext context, UserManager<ApplicationUser> userManager, CancellationToken cancellationToken)
    {
        var self = userManager.GetUserId(context.User);
        var admins = (await userManager.GetUsersInRoleAsync(Roles.Admin)).Select(u => u.Id).ToHashSet();
        var users = await userManager.Users.AsNoTracking().OrderBy(u => u.UserName).ToListAsync(cancellationToken);
        return Results.Ok(users.Select(u => ToDto(u, admins.Contains(u.Id) ? Roles.Admin : Roles.Viewer, self)).ToList());
    }

    private static async Task<IResult> CreateAsync(
        CreateUserApiRequest? request,
        HttpContext context,
        UserManager<ApplicationUser> userManager,
        SecondFactorVerifier verifier,
        IAuditLog audit,
        IOptions<AuthOptions> options,
        TimeProvider time)
    {
        context.Response.Headers.CacheControl = "no-store";
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var userName = request?.UserName?.Trim();
        if (userName is not { Length: > 0 and <= MaxUserNameLength })
        {
            errors["userName"] = [$"1 to {MaxUserNameLength} characters."];
        }

        var displayName = string.IsNullOrWhiteSpace(request?.DisplayName) ? null : request.DisplayName.Trim();
        if (displayName?.Length > ApplicationUser.DisplayNameMaxLength)
        {
            errors["displayName"] = [$"At most {ApplicationUser.DisplayNameMaxLength} characters."];
        }

        if (ParseRole(request?.Role) is not { } role)
        {
            errors["role"] = [$"One of {string.Join(", ", Roles.All)}."];
            role = string.Empty;
        }

        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        if (await userManager.GetUserAsync(context.User) is not { } actor)
        {
            return Results.Unauthorized();
        }

        if (await verifier.VerifyAsync(actor, request!.Code, reason => AuditAsync(audit, AuditAction.UserInvited, actor.Id, null, userName, false, reason)) is { } refused)
        {
            return refused;
        }

        var now = time.GetUtcNow();
        var user = new ApplicationUser { UserName = userName, DisplayName = displayName, CreatedAt = now };
        var token = ActivationLinks.Issue(user, now, options.Value.ActivationLinkLifetime);
        var created = await userManager.CreateAsync(user);
        if (!created.Succeeded)
        {
            // Identity error codes (DuplicateUserName, InvalidUserName...): the front translates them.
            await AuditAsync(audit, AuditAction.UserInvited, actor.Id, null, userName, false, "invalid");
            return Results.ValidationProblem(created.Errors
                .GroupBy(error => error.Code, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Select(error => error.Description).ToArray(), StringComparer.Ordinal));
        }

        if (!(await userManager.AddToRoleAsync(user, role)).Succeeded)
        {
            throw new InvalidOperationException("The role could not be granted.");
        }

        await AuditAsync(audit, AuditAction.UserInvited, actor.Id, user, user.UserName, true, extra: [("role", role)]);
        return Results.Created($"/api/v1/users/{user.Id}", new ActivationLinkDto(ToDto(user, role, actor.Id.ToString()), token, user.ActivationExpiresAt!.Value));
    }

    private static async Task<IResult> ChangeRoleAsync(
        Guid id,
        ChangeRoleApiRequest? request,
        HttpContext context,
        UserManager<ApplicationUser> userManager,
        SecondFactorVerifier verifier,
        IAuditLog audit)
    {
        if (ParseRole(request?.Role) is not { } role)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["role"] = [$"One of {string.Join(", ", Roles.All)}."] });
        }

        var (actor, target, failure) = await PrepareAsync(id, request!.Code, context, userManager, verifier, audit, AuditAction.UserRoleChanged);
        if (failure is not null)
        {
            return failure;
        }

        var current = await RoleOfAsync(userManager, target!);
        if (current != role)
        {
            await userManager.RemoveFromRolesAsync(target!, await userManager.GetRolesAsync(target!));
            if (!(await userManager.AddToRoleAsync(target!, role)).Succeeded)
            {
                throw new InvalidOperationException("The role could not be granted.");
            }

            // The role travels in the session: a new security stamp ends the sessions of the account (S1).
            await userManager.UpdateSecurityStampAsync(target!);
            await AuditAsync(audit, AuditAction.UserRoleChanged, actor!.Id, target, target!.UserName, true, extra: [("from", current), ("to", role)]);
        }

        return Results.Ok(ToDto(target!, role, actor!.Id.ToString()));
    }

    private static async Task<IResult> SetDisabledAsync(
        Guid id,
        bool disable,
        CodeApiRequest? request,
        HttpContext context,
        UserManager<ApplicationUser> userManager,
        SecondFactorVerifier verifier,
        IAuditLog audit,
        TimeProvider time)
    {
        var action = disable ? AuditAction.UserDisabled : AuditAction.UserEnabled;
        var (actor, target, failure) = await PrepareAsync(id, request?.Code, context, userManager, verifier, audit, action);
        if (failure is not null)
        {
            return failure;
        }

        if (disable == (target!.DisabledAt is null))
        {
            target.DisabledAt = disable ? time.GetUtcNow() : null;
            // Disabling ends every session of the account at its next request (the stamp is checked each time).
            var updated = disable ? await userManager.UpdateSecurityStampAsync(target) : await userManager.UpdateAsync(target);
            if (!updated.Succeeded)
            {
                throw new InvalidOperationException("The account could not be updated.");
            }

            await AuditAsync(audit, action, actor!.Id, target, target.UserName, true);
        }

        return Results.Ok(ToDto(target, await RoleOfAsync(userManager, target), actor!.Id.ToString()));
    }

    /// <summary>
    /// Second factor lost: authenticator key, recovery codes, passkeys and password are removed, every session ends and
    /// a new activation link lets the person choose a password and enrol again. Removing the password too means that
    /// whoever only knows the old password cannot enrol their own authenticator in between.
    /// </summary>
    private static async Task<IResult> ResetTwoFactorAsync(
        Guid id,
        CodeApiRequest? request,
        HttpContext context,
        UserManager<ApplicationUser> userManager,
        IUserStore<ApplicationUser> store,
        SecondFactorVerifier verifier,
        IAuditLog audit,
        IOptions<AuthOptions> options,
        TimeProvider time)
    {
        context.Response.Headers.CacheControl = "no-store";
        var (actor, target, failure) = await PrepareAsync(id, request?.Code, context, userManager, verifier, audit, AuditAction.UserTwoFactorReset);
        if (failure is not null)
        {
            return failure;
        }

        var passkeys = await userManager.GetPasskeysAsync(target!);
        foreach (var passkey in passkeys)
        {
            await userManager.RemovePasskeyAsync(target!, passkey.CredentialId);
        }

        if (store is IUserTwoFactorRecoveryCodeStore<ApplicationUser> codes)
        {
            await codes.ReplaceCodesAsync(target!, [], CancellationToken.None);
        }

        await userManager.SetTwoFactorEnabledAsync(target!, false);
        await userManager.ResetAuthenticatorKeyAsync(target!);
        if (await userManager.HasPasswordAsync(target!))
        {
            await userManager.RemovePasswordAsync(target!);
        }

        await userManager.ResetAccessFailedCountAsync(target!);
        await userManager.SetLockoutEndDateAsync(target!, null);
        var token = ActivationLinks.Issue(target!, time.GetUtcNow(), options.Value.ActivationLinkLifetime);
        await userManager.UpdateSecurityStampAsync(target!);

        await AuditAsync(audit, AuditAction.UserTwoFactorReset, actor!.Id, target, target!.UserName, true, extra: [("passkeys", passkeys.Count.ToString(System.Globalization.CultureInfo.InvariantCulture))]);
        return Results.Ok(new ActivationLinkDto(ToDto(target, await RoleOfAsync(userManager, target), actor.Id.ToString()), token, target.ActivationExpiresAt!.Value));
    }

    /// <summary>A new link for an account that has no password yet (the previous link expired or was lost).</summary>
    private static async Task<IResult> RenewActivationAsync(
        Guid id,
        CodeApiRequest? request,
        HttpContext context,
        UserManager<ApplicationUser> userManager,
        SecondFactorVerifier verifier,
        IAuditLog audit,
        IOptions<AuthOptions> options,
        TimeProvider time)
    {
        context.Response.Headers.CacheControl = "no-store";
        var (actor, target, failure) = await PrepareAsync(id, request?.Code, context, userManager, verifier, audit, AuditAction.UserActivationRenewed);
        if (failure is not null)
        {
            return failure;
        }

        if (await userManager.HasPasswordAsync(target!))
        {
            await AuditAsync(audit, AuditAction.UserActivationRenewed, actor!.Id, target, target!.UserName, false, "not_pending");
            return Problem(StatusCodes.Status409Conflict, "not_pending", "The account is already activated.");
        }

        var token = ActivationLinks.Issue(target!, time.GetUtcNow(), options.Value.ActivationLinkLifetime);
        if (!(await userManager.UpdateAsync(target!)).Succeeded)
        {
            throw new InvalidOperationException("The account could not be updated.");
        }

        await AuditAsync(audit, AuditAction.UserActivationRenewed, actor!.Id, target, target!.UserName, true);
        return Results.Ok(new ActivationLinkDto(ToDto(target, await RoleOfAsync(userManager, target), actor.Id.ToString()), token, target.ActivationExpiresAt!.Value));
    }

    /// <summary>
    /// The signed-in administrator, the target account of the tenant (404 otherwise: another tenant's account is not
    /// found, S19), never the administrator's own account (409 <c>self</c>), then the TOTP code.
    /// </summary>
    private static async Task<(ApplicationUser? Actor, ApplicationUser? Target, IResult? Failure)> PrepareAsync(
        Guid id,
        string? code,
        HttpContext context,
        UserManager<ApplicationUser> userManager,
        SecondFactorVerifier verifier,
        IAuditLog audit,
        AuditAction action)
    {
        if (await userManager.GetUserAsync(context.User) is not { } actor)
        {
            return (null, null, Results.Unauthorized());
        }

        if (await userManager.FindByIdAsync(id.ToString()) is not { } target)
        {
            return (actor, null, Results.NotFound());
        }

        if (target.Id == actor.Id)
        {
            await AuditAsync(audit, action, actor.Id, target, target.UserName, false, "self");
            return (actor, target, Problem(StatusCodes.Status409Conflict, "self", "Administrators cannot change their own account here."));
        }

        var refused = await verifier.VerifyAsync(actor, code, reason => AuditAsync(audit, action, actor.Id, target, target.UserName, false, reason));
        return (actor, target, refused);
    }

    private static async Task<string> RoleOfAsync(UserManager<ApplicationUser> userManager, ApplicationUser user) =>
        await userManager.IsInRoleAsync(user, Roles.Admin) ? Roles.Admin : Roles.Viewer;

    private static string? ParseRole(string? role) =>
        Roles.All.FirstOrDefault(r => string.Equals(r, role, StringComparison.OrdinalIgnoreCase));

    internal static UserDto ToDto(ApplicationUser user, string role, string? selfId) => new(
        user.Id,
        user.UserName!,
        user.DisplayName,
        role,
        user.DisabledAt is not null ? UserStatuses.Disabled : user.PasswordHash is null ? UserStatuses.Pending : UserStatuses.Active,
        user.TwoFactorEnabled,
        user.CreatedAt,
        user.LastLoginAt,
        user.DisabledAt,
        user.PasswordHash is null ? user.ActivationExpiresAt : null,
        string.Equals(user.Id.ToString(), selfId, StringComparison.OrdinalIgnoreCase));

    private static Task AuditAsync(
        IAuditLog audit,
        AuditAction action,
        Guid actorId,
        ApplicationUser? target,
        string? targetName,
        bool success,
        string? reason = null,
        params (string Key, string Value)[] extra)
    {
        var details = new Dictionary<string, string>(StringComparer.Ordinal);
        if (target is not null)
        {
            details["userId"] = target.Id.ToString();
        }

        if (reason is not null)
        {
            details["reason"] = reason;
        }

        foreach (var (key, value) in extra)
        {
            details[key] = value;
        }

        return audit.WriteAsync(new AuditEvent(action, success) { UserId = actorId, Target = targetName, Details = details }, CancellationToken.None);
    }

    private static IResult Problem(int status, string code, string title) =>
        Results.Problem(statusCode: status, title: title, extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = code });
}

internal static class UserStatuses
{
    public const string Active = "active";
    public const string Pending = "pending";
    public const string Disabled = "disabled";
}

/// <param name="Status"><c>active</c>, <c>pending</c> (activation link not used yet) or <c>disabled</c>.</param>
/// <param name="ActivationExpiresAt">With <c>pending</c>: when the current link expires.</param>
/// <param name="IsSelf">The signed-in administrator's own account, which cannot be changed here.</param>
internal sealed record UserDto(
    Guid Id,
    string UserName,
    string? DisplayName,
    string Role,
    string Status,
    bool TwoFactorEnabled,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastLoginAt,
    DateTimeOffset? DisabledAt,
    DateTimeOffset? ActivationExpiresAt,
    bool IsSelf);

/// <param name="Token">The activation token, shown once; the front builds the link from it.</param>
internal sealed record ActivationLinkDto(UserDto User, string Token, DateTimeOffset ExpiresAt)
{
    public override string ToString() => $"ActivationLinkDto {{ User = {User.UserName}, Token = ***, ExpiresAt = {ExpiresAt} }}";
}

/// <param name="Code">The administrator's current TOTP code.</param>
internal sealed record CreateUserApiRequest(string? UserName, string? DisplayName, string? Role, string? Code);

internal sealed record ChangeRoleApiRequest(string? Role, string? Code);

internal sealed record CodeApiRequest(string? Code);
