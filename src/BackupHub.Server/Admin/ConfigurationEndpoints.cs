using System.Globalization;
using System.Security.Claims;
using BackupHub.Application.Audit;
using BackupHub.Application.Configuration;
using BackupHub.Domain.Audit;
using BackupHub.Infrastructure.Identity;
using BackupHub.Server.Auth;
using Microsoft.AspNetCore.Identity;

namespace BackupHub.Server.Admin;

/// <summary>
/// <c>/api/v1/configuration</c> (F45): encrypted export and import of the tenant's configuration, for administrators.
/// Exporting with secrets and importing ask the current TOTP code again (a wrong code counts towards the lockout, S1);
/// the preview does not, as it returns no secret. Every call is audited, succeeded or not, with counts only: never the
/// passphrase, the file nor a name. The answers are never cached.
/// </summary>
internal static class ConfigurationEndpoints
{
    private const string Prefix = "/api/v1/configuration";

    /// <summary>The file in base64 in a JSON body: 16 MiB of file at most.</summary>
    private const int MaxBase64Length = (ConfigurationLimits.MaxFileBytes + 2) / 3 * 4;

    public static IEndpointRouteBuilder MapConfigurationEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup(Prefix).RequireAuthorization(AuthSetup.AdminPolicy).RequireRateLimiting(AuthSetup.RateLimitPolicy);
        group.MapPost("/export", ExportAsync);
        group.MapPost("/import/preview", PreviewAsync);
        group.MapPost("/import", ImportAsync);
        return endpoints;
    }

    private static async Task<IResult> ExportAsync(
        ExportConfigurationRequest? request,
        HttpContext context,
        UserManager<ApplicationUser> userManager,
        IConfigurationTransfer transfer,
        IAuditLog audit,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (await userManager.GetUserAsync(context.User) is not { } user)
        {
            return Results.Unauthorized();
        }

        var includeSecrets = request?.IncludeSecrets == true;
        var details = new Dictionary<string, string>(StringComparer.Ordinal) { ["includesSecrets"] = includeSecrets ? "true" : "false" };
        if (includeSecrets && await VerifyCodeAsync(userManager, user, request?.Code, reason => AuditAsync(audit, AuditAction.ConfigurationExported, user.Id, false, details, reason)) is { } refusal)
        {
            return refusal;
        }

        var result = await transfer.ExportAsync(request?.Passphrase ?? string.Empty, includeSecrets, cancellationToken);
        if (result.Outcome != ConfigurationOutcome.Done)
        {
            await AuditAsync(audit, AuditAction.ConfigurationExported, user.Id, false, details, Code(result.Outcome));
            return Refused(result.Outcome, result.Errors, null);
        }

        foreach (var (kind, count) in result.Value!.Counts)
        {
            details[kind] = count.ToString(CultureInfo.InvariantCulture);
        }

        await AuditAsync(audit, AuditAction.ConfigurationExported, user.Id, true, details, null);
        var name = $"configuration-{timeProvider.GetUtcNow():yyyyMMdd-HHmm}.bhcfg";
        return Results.File(result.Value.File, "application/octet-stream", name);
    }

    private static async Task<IResult> PreviewAsync(
        ImportConfigurationRequest? request,
        HttpContext context,
        UserManager<ApplicationUser> userManager,
        IConfigurationTransfer transfer,
        IAuditLog audit,
        CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (await userManager.GetUserAsync(context.User) is not { } user)
        {
            return Results.Unauthorized();
        }

        if (Parse(request, out var details) is not { } parsed)
        {
            return InvalidRequest(details);
        }

        var result = await transfer.PreviewAsync(parsed, cancellationToken);
        await AuditImportAsync(audit, AuditAction.ConfigurationImportPreviewed, user.Id, parsed, result);
        return result.Outcome == ConfigurationOutcome.Done ? Results.Ok(result.Preview) : Refused(result.Outcome, result.Errors, result.Preview);
    }

    private static async Task<IResult> ImportAsync(
        ImportConfigurationRequest? request,
        HttpContext context,
        UserManager<ApplicationUser> userManager,
        IConfigurationTransfer transfer,
        IAuditLog audit,
        CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (await userManager.GetUserAsync(context.User) is not { } user)
        {
            return Results.Unauthorized();
        }

        if (Parse(request, out var errors) is not { } parsed)
        {
            return InvalidRequest(errors);
        }

        if (string.IsNullOrEmpty(parsed.Fingerprint))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["fingerprint"] = ["The fingerprint of the preview is required."] });
        }

        var details = new Dictionary<string, string>(StringComparer.Ordinal) { ["mode"] = ModeName(parsed.Mode) };
        if (await VerifyCodeAsync(userManager, user, request?.Code, reason => AuditAsync(audit, AuditAction.ConfigurationImported, user.Id, false, details, reason)) is { } refusal)
        {
            return refusal;
        }

        var result = await transfer.ImportAsync(parsed, cancellationToken);
        await AuditImportAsync(audit, AuditAction.ConfigurationImported, user.Id, parsed, result);
        return result.Outcome == ConfigurationOutcome.Done ? Results.Ok(result.Preview) : Refused(result.Outcome, result.Errors, result.Preview);
    }

    /// <summary>The service's request, or null with the fields in error.</summary>
    private static ImportRequest? Parse(ImportConfigurationRequest? request, out Dictionary<string, string[]> errors)
    {
        errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        ImportMode mode = ImportMode.Merge;
        if (request?.Mode is { } name && !TryParseMode(name, out mode))
        {
            errors["mode"] = ["merge or replace."];
        }

        byte[]? file = null;
        if (string.IsNullOrEmpty(request?.File))
        {
            errors["file"] = ["The file is required."];
        }
        else if (request.File.Length > MaxBase64Length)
        {
            errors["file"] = ["The file is too large."];
        }
        else
        {
            var buffer = new byte[request.File.Length / 4 * 3 + 3];
            if (Convert.TryFromBase64String(request.File, buffer, out var written))
            {
                file = buffer[..written];
            }
            else
            {
                errors["file"] = ["The file must be sent in base64."];
            }
        }

        if (request?.AgentMap is { Count: > 1000 })
        {
            errors["agentMap"] = ["At most 1000 agents."];
        }

        return errors.Count > 0 || file is null
            ? null
            : new ImportRequest(file, request!.Passphrase ?? string.Empty, mode, request.AgentMap, request.Fingerprint);
    }

    private static IResult InvalidRequest(Dictionary<string, string[]> errors) =>
        errors.TryGetValue("file", out var messages) && messages[0].Contains("too large", StringComparison.Ordinal)
            ? Problem(StatusCodes.Status413PayloadTooLarge, "file_too_large", "The file is too large.")
            : Results.ValidationProblem(errors);

    private static bool TryParseMode(string value, out ImportMode mode)
    {
        mode = ImportMode.Merge;
        switch (value)
        {
            case "merge":
                return true;
            case "replace":
                mode = ImportMode.Replace;
                return true;
            default:
                return false;
        }
    }

    private static string ModeName(ImportMode mode) => mode == ImportMode.Replace ? "replace" : "merge";

    private static string Code(ConfigurationOutcome outcome) => outcome switch
    {
        ConfigurationOutcome.Invalid => "invalid",
        ConfigurationOutcome.InvalidFile => "invalid_file",
        ConfigurationOutcome.UnsupportedVersion => "unsupported_version",
        ConfigurationOutcome.WrongPassphraseOrAltered => "invalid_file_or_passphrase",
        ConfigurationOutcome.TooLarge => "file_too_large",
        ConfigurationOutcome.Busy => "configuration_busy",
        ConfigurationOutcome.Conflicts => "import_conflicts",
        ConfigurationOutcome.PreviewStale => "import_preview_stale",
        ConfigurationOutcome.KeysUnreadable => "keys_unreadable",
        _ => "done",
    };

    private static IResult Refused(ConfigurationOutcome outcome, IReadOnlyDictionary<string, string[]>? errors, ImportPreview? preview)
    {
        var code = Code(outcome);
        var (status, title) = outcome switch
        {
            ConfigurationOutcome.Invalid => (StatusCodes.Status400BadRequest, "Invalid request."),
            ConfigurationOutcome.InvalidFile => (StatusCodes.Status400BadRequest, "This is not a configuration file."),
            ConfigurationOutcome.UnsupportedVersion => (StatusCodes.Status400BadRequest, "This file comes from a version this server cannot read."),
            ConfigurationOutcome.WrongPassphraseOrAltered => (StatusCodes.Status400BadRequest, "Wrong passphrase, or the file was altered."),
            ConfigurationOutcome.TooLarge => (StatusCodes.Status413PayloadTooLarge, "The file is too large."),
            ConfigurationOutcome.Busy => (StatusCodes.Status409Conflict, "Another export or import is running."),
            ConfigurationOutcome.Conflicts => (StatusCodes.Status409Conflict, "The import has conflicts: nothing was written."),
            ConfigurationOutcome.PreviewStale => (StatusCodes.Status409Conflict, "The configuration changed since the preview: nothing was written."),
            _ => (StatusCodes.Status409Conflict, "The server's keys cannot decrypt the secrets."),
        };
        if (outcome == ConfigurationOutcome.Invalid && errors is not null)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>(errors));
        }

        var extensions = new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = code };
        if (preview is not null)
        {
            extensions["preview"] = preview;
        }

        return Results.Problem(statusCode: status, title: title, extensions: extensions);
    }

    private static Task AuditImportAsync(IAuditLog audit, AuditAction action, Guid userId, ImportRequest request, ConfigurationResult<ImportPreview> result)
    {
        var details = new Dictionary<string, string>(StringComparer.Ordinal) { ["mode"] = ModeName(request.Mode) };
        if (result.Preview is { } preview)
        {
            details["includesSecrets"] = preview.IncludesSecrets ? "true" : "false";
            details["added"] = preview.Counts.Added.ToString(CultureInfo.InvariantCulture);
            details["updated"] = preview.Counts.Updated.ToString(CultureInfo.InvariantCulture);
            details["deleted"] = preview.Counts.Deleted.ToString(CultureInfo.InvariantCulture);
            details["skipped"] = preview.Counts.Skipped.ToString(CultureInfo.InvariantCulture);
            details["conflicts"] = preview.Counts.Conflicts.ToString(CultureInfo.InvariantCulture);
        }

        var success = result.Outcome == ConfigurationOutcome.Done;
        return AuditAsync(audit, action, userId, success, details, success ? null : Code(result.Outcome));
    }

    private static Task AuditAsync(IAuditLog audit, AuditAction action, Guid userId, bool success, Dictionary<string, string> details, string? reason)
    {
        var written = new Dictionary<string, string>(details, StringComparer.Ordinal);
        if (reason is not null)
        {
            written["reason"] = reason;
        }

        return audit.WriteAsync(new AuditEvent(action, success) { UserId = userId, Details = written }, CancellationToken.None);
    }

    /// <summary>Null when the code is right; otherwise the answer, after counting a wrong code like a failed sign-in (S1).</summary>
    private static async Task<IResult?> VerifyCodeAsync(UserManager<ApplicationUser> userManager, ApplicationUser user, string? rawCode, Func<string, Task> auditRefusal)
    {
        var code = rawCode?.Replace(" ", string.Empty, StringComparison.Ordinal).Replace("-", string.Empty, StringComparison.Ordinal);
        if (string.IsNullOrEmpty(code) || code.Length > 16)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["code"] = ["The authenticator code is required."] });
        }

        if (await userManager.IsLockedOutAsync(user))
        {
            await auditRefusal("locked_out");
            return Problem(StatusCodes.Status403Forbidden, "locked_out", "The account is locked: try again later.");
        }

        var valid = user.TwoFactorEnabled
            && await userManager.VerifyTwoFactorTokenAsync(user, userManager.Options.Tokens.AuthenticatorTokenProvider, code);
        if (!valid)
        {
            await userManager.AccessFailedAsync(user);
            await auditRefusal("invalid_code");
            return Problem(StatusCodes.Status400BadRequest, "invalid_code", "Invalid code.");
        }

        await userManager.ResetAccessFailedCountAsync(user);
        return null;
    }

    private static IResult Problem(int status, string code, string title) =>
        Results.Problem(statusCode: status, title: title, extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = code });
}

/// <param name="Passphrase">12 to 1024 characters; never stored nor logged.</param>
/// <param name="Code">The current TOTP code: required with <c>IncludeSecrets</c>.</param>
internal sealed record ExportConfigurationRequest(string? Passphrase, bool? IncludeSecrets, string? Code)
{
    public override string ToString() => $"ExportConfigurationRequest {{ IncludeSecrets = {IncludeSecrets}, Passphrase = *** }}";
}

/// <param name="File">The <c>.bhcfg</c> file in base64.</param>
/// <param name="Mode"><c>merge</c> (default) or <c>replace</c>.</param>
/// <param name="AgentMap">Agent of the file to agent of this instance, for agents enrolled again.</param>
/// <param name="Code">The current TOTP code: required to import.</param>
/// <param name="Fingerprint">The preview's: required to import.</param>
internal sealed record ImportConfigurationRequest(
    string? File,
    string? Passphrase,
    string? Mode,
    Dictionary<Guid, Guid>? AgentMap,
    string? Code,
    string? Fingerprint)
{
    public override string ToString() => $"ImportConfigurationRequest {{ Mode = {Mode}, Passphrase = *** }}";
}
