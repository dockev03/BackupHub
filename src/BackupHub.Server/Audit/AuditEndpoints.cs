using System.Globalization;
using BackupHub.Application.Audit;
using BackupHub.Domain.Audit;
using BackupHub.Server.Auth;

namespace BackupHub.Server.Audit;

/// <summary><c>GET /api/v1/audit</c>: read-only, paginated, newest first. There is no endpoint to change or delete entries (S7).</summary>
internal static class AuditEndpoints
{
    public static IEndpointRouteBuilder MapAuditEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/audit", ListAsync).RequireAuthorization(AuthSetup.ReaderPolicy);
        return endpoints;
    }

    private static async Task<IResult> ListAsync(
        IAuditQuery query,
        string? page,
        string? pageSize,
        string? action,
        string? success,
        string? from,
        string? to,
        CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var filter = new AuditFilter(
            Page: ParseInt(page, nameof(page), 1, 1, int.MaxValue, errors),
            PageSize: ParseInt(pageSize, nameof(pageSize), AuditFilter.DefaultPageSize, 1, AuditFilter.MaxPageSize, errors),
            Action: ParseAction(action, errors),
            Success: ParseBool(success, errors),
            From: ParseDate(from, nameof(from), errors),
            To: ParseDate(to, nameof(to), errors));

        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        return Results.Ok(await query.ListAsync(filter, cancellationToken));
    }

    private static int ParseInt(string? value, string name, int fallback, int min, int max, Dictionary<string, string[]> errors)
    {
        if (string.IsNullOrEmpty(value))
        {
            return fallback;
        }

        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed >= min && parsed <= max)
        {
            return parsed;
        }

        errors[name] = [$"Must be an integer between {min} and {max}."];
        return fallback;
    }

    private static AuditAction? ParseAction(string? value, Dictionary<string, string[]> errors)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        // Names only: a number would bypass Enum.IsDefined.
        if (!char.IsDigit(value[0]) && Enum.TryParse<AuditAction>(value, ignoreCase: true, out var action) && Enum.IsDefined(action))
        {
            return action;
        }

        errors["action"] = ["Unknown action."];
        return null;
    }

    private static bool? ParseBool(string? value, Dictionary<string, string[]> errors)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        if (bool.TryParse(value, out var parsed))
        {
            return parsed;
        }

        errors["success"] = ["Must be true or false."];
        return null;
    }

    private static DateTimeOffset? ParseDate(string? value, string name, Dictionary<string, string[]> errors)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
        {
            return parsed;
        }

        errors[name] = ["Must be an ISO 8601 date."];
        return null;
    }
}
