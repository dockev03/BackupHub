using BackupHub.Server.Auth;
using BackupHub.Server.Configuration;
using Microsoft.Extensions.Options;

namespace BackupHub.Server.Admin;

/// <summary><c>GET /api/v1/admin/server</c>: read-only view of how the server is configured to be reached (first-run wizard).</summary>
internal static class ServerInfoEndpoints
{
    public static IEndpointRouteBuilder MapServerInfoEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/admin/server", (IOptions<ServerOptions> server) =>
            Results.Ok(new ServerInfoResponse(server.Value.PublicUrl?.AbsoluteUri)))
            .RequireAuthorization(AuthSetup.AdminPolicy);
        return endpoints;
    }

    /// <summary><c>PublicUrl</c> is <c>BackupHub:PublicUrl</c> as configured at startup, or <c>null</c>. It cannot be changed from the UI.</summary>
    public sealed record ServerInfoResponse(string? PublicUrl);
}
