using BackupHub.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;

namespace BackupHub.Server.Auth;

/// <summary>
/// The one check of the current TOTP code before a critical action (10c-2, SECURITY.md S1): revealing a repository
/// password, revoking an agent, deleting a destination or snapshots, overwriting a database, restoring on another
/// agent, updating an agent, exporting with secrets, importing, managing passkeys and other accounts. A wrong code
/// counts towards the account lockout like a failed sign-in; the caller audits the refusal with the given reason.
/// </summary>
internal sealed class SecondFactorVerifier(UserManager<ApplicationUser> userManager)
{
    public const int MaxCodeLength = 16;

    public const string LockedOut = "locked_out";

    public const string InvalidCode = "invalid_code";

    /// <summary>The code without spaces and dashes; null when absent or longer than any TOTP code.</summary>
    public static string? Normalize(string? rawCode)
    {
        var code = rawCode?.Replace(" ", string.Empty, StringComparison.Ordinal).Replace("-", string.Empty, StringComparison.Ordinal);
        return string.IsNullOrEmpty(code) || code.Length > MaxCodeLength ? null : code;
    }

    /// <summary>
    /// Null when <paramref name="code"/> (already normalized) is the current code of <paramref name="user"/>;
    /// otherwise <see cref="LockedOut"/> or <see cref="InvalidCode"/>, the wrong code counted for the lockout.
    /// </summary>
    public async Task<string?> CheckAsync(ApplicationUser user, string code)
    {
        if (await userManager.IsLockedOutAsync(user))
        {
            return LockedOut;
        }

        var valid = user.TwoFactorEnabled
            && await userManager.VerifyTwoFactorTokenAsync(user, userManager.Options.Tokens.AuthenticatorTokenProvider, code);
        if (!valid)
        {
            // Counted like a failed sign-in: guessing codes here locks the account as the login page would (S1).
            await userManager.AccessFailedAsync(user);
            return InvalidCode;
        }

        await userManager.ResetAccessFailedCountAsync(user);
        return null;
    }

    /// <summary>
    /// Null when the code is right; otherwise the answer (400 validation problem when absent, 403 <c>locked_out</c>,
    /// 400 <c>invalid_code</c>), after <paramref name="auditRefusal"/> was called with the reason of a refused code.
    /// </summary>
    public async Task<IResult?> VerifyAsync(ApplicationUser user, string? rawCode, Func<string, Task> auditRefusal, string requiredMessage = "The authenticator code is required.")
    {
        if (Normalize(rawCode) is not { } code)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["code"] = [requiredMessage] });
        }

        if (await CheckAsync(user, code) is not { } reason)
        {
            return null;
        }

        await auditRefusal(reason);
        return Rejection(reason);
    }

    /// <summary>The answer to a refused code: 403 <c>locked_out</c> or 400 <c>invalid_code</c>.</summary>
    public static IResult Rejection(string reason) => reason == LockedOut
        ? Problem(StatusCodes.Status403Forbidden, LockedOut, "The account is locked: try again later.")
        : Problem(StatusCodes.Status400BadRequest, InvalidCode, "Invalid code.");

    private static IResult Problem(int status, string code, string title) =>
        Results.Problem(statusCode: status, title: title, extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = code });
}
