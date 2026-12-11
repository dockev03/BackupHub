using BackupHub.Application.Dashboard;
using BackupHub.Server.Auth;

namespace BackupHub.Server.Dashboard;

/// <summary><c>GET /api/v1/dashboard</c>: everything the dashboard shows, in one answer, for every signed-in user.</summary>
internal static class DashboardEndpoints
{
    public static IEndpointRouteBuilder MapDashboardEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/dashboard", GetAsync).RequireAuthorization(AuthSetup.ReaderPolicy);
        return endpoints;
    }

    private static async Task<IResult> GetAsync(IDashboard dashboard, TimeProvider time, CancellationToken cancellationToken) =>
        Results.Ok(await dashboard.GetAsync(time.GetUtcNow(), cancellationToken));
}
