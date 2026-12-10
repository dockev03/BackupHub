using BackupHub.Domain.Jobs;
using BackupHub.Server.Auth;

namespace BackupHub.Server.Jobs;

/// <summary>
/// <c>POST /api/v1/schedules/preview</c>: the next runs of a schedule, worked out with the parser the jobs and the agents
/// use, so the editor needs no cron library of its own. Open to every signed-in user; touches no data.
/// </summary>
internal static class ScheduleEndpoints
{
    /// <summary>Runs shown by the editor (PHASE-05: the next 5).</summary>
    internal const int PreviewCount = 5;

    public static IEndpointRouteBuilder MapScheduleEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/v1/schedules/preview", Preview).RequireAuthorization(AuthSetup.ReaderPolicy);
        return endpoints;
    }

    private static IResult Preview(SchedulePreviewRequest? request, ICronSchedule cron, TimeProvider timeProvider)
    {
        if (string.IsNullOrWhiteSpace(request?.Cron))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>(StringComparer.Ordinal) { ["schedule.cron"] = ["The cron expression is required."] });
        }

        if (!JobSchedule.TryCreate(new JobScheduleInput(request.Cron, request.TimeZone, null), cron, out var schedule, out var errors))
        {
            return Results.ValidationProblem(errors);
        }

        var next = schedule!.NextOccurrences(cron, timeProvider.GetUtcNow(), PreviewCount);
        return Results.Ok(new SchedulePreviewResponse(schedule.Cron, schedule.TimeZone, next));
    }
}

internal sealed record SchedulePreviewRequest(string? Cron, string? TimeZone);

/// <param name="Cron">The expression as it would be stored (spaces normalized).</param>
/// <param name="Occurrences">In UTC; fewer than 5 when the expression stops (a date that comes back rarely).</param>
internal sealed record SchedulePreviewResponse(string Cron, string TimeZone, IReadOnlyList<DateTimeOffset> Occurrences);
