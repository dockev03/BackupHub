using System.Security.Claims;
using BackupHub.Application.Jobs;
using BackupHub.Server.Auth;

namespace BackupHub.Server.Jobs;

/// <summary>
/// Space used and quotas (F13): <c>GET /api/v1/destinations/storage</c> for every signed-in user, and
/// <c>POST /api/v1/repositories/{id}/stats/refresh</c> for administrators (audited), answered at once: the agent
/// measures in the background and the next read shows it.
/// </summary>
internal static class StorageEndpoints
{
    public static IEndpointRouteBuilder MapStorageEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/destinations/storage", GetAsync).RequireAuthorization(AuthSetup.ReaderPolicy);
        endpoints.MapPost("/api/v1/repositories/{id:guid}/stats/refresh", RefreshAsync).RequireAuthorization(AuthSetup.AdminPolicy);
        return endpoints;
    }

    private static async Task<IResult> GetAsync(IStorageStats stats, CancellationToken cancellationToken) =>
        Results.Ok(await stats.GetOverviewAsync(cancellationToken));

    private static async Task<IResult> RefreshAsync(Guid id, HttpContext context, IStorageStats stats, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
        {
            return Results.Unauthorized();
        }

        return await stats.RefreshAsync(id, userId, cancellationToken) switch
        {
            StatsRefreshOutcome.Requested => Results.Accepted(),
            StatsRefreshOutcome.NotFound => Results.NotFound(),
            StatsRefreshOutcome.NotInitialized => Conflict("repository_not_initialized", "No run created the repository yet."),
            StatsRefreshOutcome.AgentOffline => Conflict("agent_offline", "The repository's agent is not connected."),
            _ => Conflict("no_job", "No job uses the repository any more."),
        };
    }

    private static IResult Conflict(string code, string title) =>
        Results.Problem(statusCode: StatusCodes.Status409Conflict, title: title, extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = code });
}
