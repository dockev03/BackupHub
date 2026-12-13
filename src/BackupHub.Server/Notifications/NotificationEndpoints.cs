using System.Security.Claims;
using BackupHub.Application.Notifications;
using BackupHub.Domain.Notifications;
using BackupHub.Server.Auth;

namespace BackupHub.Server.Notifications;

/// <summary>
/// Notifications (phase 08, F30, F31, W03) under <c>/api/v1/notifications</c>: channels (with « Send a test »), rules, the
/// send log and the templates (with a preview on sample data). Administrators only; the URL and the token of a channel are
/// never returned.
/// </summary>
internal static class NotificationEndpoints
{
    public static IEndpointRouteBuilder MapNotificationEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/notifications").RequireAuthorization(AuthSetup.AdminPolicy);
        group.MapGet("/channels", ListChannelsAsync);
        group.MapPost("/channels", CreateChannelAsync);
        group.MapPut("/channels/{channelId:guid}", UpdateChannelAsync);
        group.MapDelete("/channels/{channelId:guid}", DeleteChannelAsync);
        group.MapPost("/channels/{channelId:guid}/test", TestChannelAsync);
        group.MapGet("/rules", ListRulesAsync);
        group.MapPost("/rules", CreateRuleAsync);
        group.MapPut("/rules/{ruleId:guid}", UpdateRuleAsync);
        group.MapDelete("/rules/{ruleId:guid}", DeleteRuleAsync);
        group.MapGet("/deliveries", DeliveriesAsync);
        group.MapGet("/templates", ListTemplatesAsync);
        group.MapPost("/templates/preview", PreviewTemplateAsync);
        group.MapGet("/templates/{notificationEvent}/{locale}/{kind}", GetTemplateAsync);
        group.MapPut("/templates/{notificationEvent}/{locale}/{kind}", SaveTemplateAsync);
        group.MapDelete("/templates/{notificationEvent}/{locale}/{kind}", ResetTemplateAsync);
        group.MapGet("/settings", GetSettingsAsync);
        group.MapPut("/settings", SaveSettingsAsync);
        group.MapPost("/report/send", SendReportAsync);
        // The anomalies are read like the runs: by every signed-in user.
        endpoints.MapGet("/api/v1/anomalies", ListAnomaliesAsync).RequireAuthorization(AuthSetup.ReaderPolicy);
        return endpoints;
    }

    private static async Task<IResult> ListChannelsAsync(INotificationAdmin admin, CancellationToken cancellationToken) =>
        Results.Ok(await admin.ListChannelsAsync(cancellationToken));

    private static async Task<IResult> CreateChannelAsync(NotificationChannelInput? input, HttpContext context, INotificationAdmin admin, CancellationToken cancellationToken) =>
        !TryUserId(context, out var userId)
            ? Results.Unauthorized()
            : ToResult(await admin.CreateChannelAsync(input ?? EmptyChannel, userId, cancellationToken), created: true);

    private static async Task<IResult> UpdateChannelAsync(Guid channelId, NotificationChannelInput? input, HttpContext context, INotificationAdmin admin, CancellationToken cancellationToken) =>
        !TryUserId(context, out var userId)
            ? Results.Unauthorized()
            : ToResult(await admin.UpdateChannelAsync(channelId, input ?? EmptyChannel, userId, cancellationToken));

    private static async Task<IResult> DeleteChannelAsync(Guid channelId, HttpContext context, INotificationAdmin admin, CancellationToken cancellationToken) =>
        !TryUserId(context, out var userId)
            ? Results.Unauthorized()
            : ToNoContent(await admin.DeleteChannelAsync(channelId, userId, cancellationToken));

    private static async Task<IResult> TestChannelAsync(Guid channelId, HttpContext context, INotificationAdmin admin, CancellationToken cancellationToken)
    {
        if (!TryUserId(context, out var userId))
        {
            return Results.Unauthorized();
        }

        var result = await admin.TestChannelAsync(channelId, userId, cancellationToken);
        if (result.Outcome == NotificationOutcome.NotFound)
        {
            return Results.NotFound();
        }

        var test = result.Value!;
        if (test.Sent)
        {
            return Results.Ok(new { sent = true });
        }

        var status = test.Code switch
        {
            "no_recipient" or "smtp_not_configured" or "private_network_blocked" => StatusCodes.Status409Conflict,
            _ => StatusCodes.Status502BadGateway,
        };
        return Problem(status, "The test was not sent.", test.Code!, test.Error);
    }

    private static async Task<IResult> ListRulesAsync(INotificationAdmin admin, CancellationToken cancellationToken) =>
        Results.Ok(await admin.ListRulesAsync(cancellationToken));

    private static async Task<IResult> CreateRuleAsync(NotificationRuleInput? input, HttpContext context, INotificationAdmin admin, CancellationToken cancellationToken) =>
        !TryUserId(context, out var userId)
            ? Results.Unauthorized()
            : ToResult(await admin.CreateRuleAsync(input ?? EmptyRule, userId, cancellationToken), created: true);

    private static async Task<IResult> UpdateRuleAsync(Guid ruleId, NotificationRuleInput? input, HttpContext context, INotificationAdmin admin, CancellationToken cancellationToken) =>
        !TryUserId(context, out var userId)
            ? Results.Unauthorized()
            : ToResult(await admin.UpdateRuleAsync(ruleId, input ?? EmptyRule, userId, cancellationToken));

    private static async Task<IResult> DeleteRuleAsync(Guid ruleId, HttpContext context, INotificationAdmin admin, CancellationToken cancellationToken) =>
        !TryUserId(context, out var userId)
            ? Results.Unauthorized()
            : ToNoContent(await admin.DeleteRuleAsync(ruleId, userId, cancellationToken));

    private static async Task<IResult> DeliveriesAsync(int? limit, INotificationAdmin admin, CancellationToken cancellationToken) =>
        Results.Ok(await admin.ListDeliveriesAsync(limit ?? 50, cancellationToken));

    private static async Task<IResult> ListTemplatesAsync(IMessageTemplateAdmin templates, CancellationToken cancellationToken) =>
        Results.Ok(await templates.ListAsync(cancellationToken));

    private static async Task<IResult> GetTemplateAsync(string notificationEvent, string locale, string kind, IMessageTemplateAdmin templates, CancellationToken cancellationToken) =>
        ToResult(await templates.GetAsync(notificationEvent, locale, kind, cancellationToken));

    private static async Task<IResult> SaveTemplateAsync(string notificationEvent, string locale, string kind, MessageTemplateInput? input, HttpContext context, IMessageTemplateAdmin templates, CancellationToken cancellationToken) =>
        !TryUserId(context, out var userId)
            ? Results.Unauthorized()
            : ToResult(await templates.SaveAsync(notificationEvent, locale, kind, input ?? new MessageTemplateInput(null, null, null), userId, cancellationToken));

    private static async Task<IResult> ResetTemplateAsync(string notificationEvent, string locale, string kind, HttpContext context, IMessageTemplateAdmin templates, CancellationToken cancellationToken) =>
        !TryUserId(context, out var userId)
            ? Results.Unauthorized()
            : ToResult(await templates.ResetAsync(notificationEvent, locale, kind, userId, cancellationToken));

    private static async Task<IResult> PreviewTemplateAsync(MessageTemplatePreviewInput? input, IMessageTemplateAdmin templates, CancellationToken cancellationToken) =>
        ToResult(await templates.PreviewAsync(input ?? new MessageTemplatePreviewInput(null, null, null, null, null, null), cancellationToken));

    private static async Task<IResult> GetSettingsAsync(INotificationSettingsAdmin settings, CancellationToken cancellationToken) =>
        Results.Ok(await settings.GetAsync(cancellationToken));

    private static async Task<IResult> SaveSettingsAsync(NotificationSettingsInput? input, HttpContext context, INotificationSettingsAdmin settings, CancellationToken cancellationToken) =>
        !TryUserId(context, out var userId)
            ? Results.Unauthorized()
            : ToResult(await settings.SaveAsync(input ?? new NotificationSettingsInput(null, null, null, null), userId, cancellationToken));

    private static async Task<IResult> SendReportAsync(HttpContext context, INotificationSettingsAdmin settings, CancellationToken cancellationToken)
    {
        if (!TryUserId(context, out var userId))
        {
            return Results.Unauthorized();
        }

        var result = await settings.SendReportNowAsync(userId, cancellationToken);
        return result.Outcome == NotificationOutcome.Done ? Results.Ok(new { queued = result.Value }) : Conflict(result.Code);
    }

    private static async Task<IResult> ListAnomaliesAsync(Guid? jobId, int? limit, INotificationSettingsAdmin settings, CancellationToken cancellationToken) =>
        Results.Ok(await settings.ListAnomaliesAsync(jobId, limit ?? 50, cancellationToken));

    private static readonly NotificationChannelInput EmptyChannel = new(null, null, null, null, null, null, null, null);

    private static readonly NotificationRuleInput EmptyRule = new(null, null, null, null, null, null, null, null, null, null);

    private static IResult ToResult<T>(NotificationResult<T> result, bool created = false) => result.Outcome switch
    {
        NotificationOutcome.Done when created => Results.Json(result.Value, statusCode: StatusCodes.Status201Created),
        NotificationOutcome.Done => Results.Ok(result.Value),
        NotificationOutcome.NotFound => Results.NotFound(),
        NotificationOutcome.Invalid => Results.ValidationProblem(new Dictionary<string, string[]>(result.Errors!)),
        _ => Conflict(result.Code),
    };

    private static IResult ToNoContent(NotificationResult<bool> result) => result.Outcome switch
    {
        NotificationOutcome.Done => Results.NoContent(),
        NotificationOutcome.NotFound => Results.NotFound(),
        _ => Conflict(result.Code),
    };

    private static IResult Conflict(string? code) => Problem(
        StatusCodes.Status409Conflict,
        code switch
        {
            "channel_in_use" => "The channel is used by a rule.",
            "channel_default" => "The default e-mail channel carries the job alerts and cannot be deleted.",
            "rule_owned_by_job" => "This rule belongs to a job's e-mail alerts: change it in the job.",
            "no_report_rule" => "No enabled rule takes the weekly report: add one first.",
            _ => "Refused.",
        },
        code ?? "conflict",
        null);

    private static IResult Problem(int status, string title, string code, string? message) => Results.Problem(
        statusCode: status,
        title: title,
        detail: message,
        extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = code, ["message"] = message });

    private static bool TryUserId(HttpContext context, out Guid userId) =>
        Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out userId);
}
