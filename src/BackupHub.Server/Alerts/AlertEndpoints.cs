using System.Security.Claims;
using BackupHub.Application.Alerts;
using BackupHub.Server.Auth;

namespace BackupHub.Server.Alerts;

/// <summary>
/// E-mail alerts (F36): the SMTP server, a test message and the send queue under <c>/api/v1/admin/email</c>, and the
/// alert thresholds under <c>/api/v1/settings/alerts</c>. Administrators only; the password is never returned.
/// </summary>
internal static class AlertEndpoints
{
    public static IEndpointRouteBuilder MapAlertEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var email = endpoints.MapGroup("/api/v1/admin/email").RequireAuthorization(AuthSetup.AdminPolicy);
        email.MapGet(string.Empty, GetEmailAsync);
        email.MapPut(string.Empty, SaveEmailAsync);
        email.MapPost("/test", TestAsync);
        email.MapGet("/outbox", OutboxAsync);

        var thresholds = endpoints.MapGroup("/api/v1/settings/alerts");
        thresholds.MapGet(string.Empty, GetThresholdsAsync).RequireAuthorization(AuthSetup.ReaderPolicy);
        thresholds.MapPut(string.Empty, SaveThresholdsAsync).RequireAuthorization(AuthSetup.AdminPolicy);
        return endpoints;
    }

    private static async Task<IResult> GetEmailAsync(IEmailAdmin admin, CancellationToken cancellationToken) =>
        Results.Ok(await admin.GetAsync(cancellationToken));

    private static async Task<IResult> SaveEmailAsync(EmailSettingsInput? input, HttpContext context, IEmailAdmin admin, CancellationToken cancellationToken)
    {
        if (!TryUserId(context, out var userId))
        {
            return Results.Unauthorized();
        }

        var result = await admin.SaveAsync(input ?? new EmailSettingsInput(null, null, null, null, null, null, null, null), userId, cancellationToken);
        return result.Succeeded ? Results.Ok(result.Settings) : Results.ValidationProblem(new Dictionary<string, string[]>(result.Errors!));
    }

    private static async Task<IResult> TestAsync(TestEmailRequest? request, HttpContext context, IEmailAdmin admin, CancellationToken cancellationToken)
    {
        if (!TryUserId(context, out var userId))
        {
            return Results.Unauthorized();
        }

        var result = await admin.SendTestAsync(request?.Recipient, userId, cancellationToken);
        if (result.Sent)
        {
            return Results.Ok(new { sent = true });
        }

        var status = result.Code switch
        {
            "invalid_recipient" => StatusCodes.Status400BadRequest,
            "not_configured" => StatusCodes.Status409Conflict,
            _ => StatusCodes.Status502BadGateway,
        };
        return Results.Problem(
            statusCode: status,
            title: "The test e-mail was not sent.",
            detail: result.Error,
            extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = result.Code, ["message"] = result.Error });
    }

    private static async Task<IResult> OutboxAsync(int? limit, IEmailAdmin admin, CancellationToken cancellationToken) =>
        Results.Ok(await admin.ListOutboxAsync(limit ?? 50, cancellationToken));

    private static async Task<IResult> GetThresholdsAsync(IAlertThresholds thresholds, CancellationToken cancellationToken) =>
        Results.Ok(await thresholds.GetAsync(cancellationToken));

    private static async Task<IResult> SaveThresholdsAsync(AlertThresholdsInput? input, HttpContext context, IAlertThresholds thresholds, CancellationToken cancellationToken)
    {
        if (!TryUserId(context, out var userId))
        {
            return Results.Unauthorized();
        }

        var result = await thresholds.SaveAsync(input ?? new AlertThresholdsInput(null, null), userId, cancellationToken);
        return result.Succeeded ? Results.Ok(result.Thresholds) : Results.ValidationProblem(new Dictionary<string, string[]>(result.Errors!));
    }

    private static bool TryUserId(HttpContext context, out Guid userId) =>
        Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out userId);
}

internal sealed record TestEmailRequest(string? Recipient);
