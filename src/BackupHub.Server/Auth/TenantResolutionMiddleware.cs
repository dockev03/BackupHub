using System.Security.Claims;
using BackupHub.Application.Tenants;
using BackupHub.Infrastructure.Tenants;

namespace BackupHub.Server.Auth;

/// <summary>
/// Puts the tenant of the signed-in session in the request scope (S19). It comes from the claim set at sign-in,
/// which the cookie protects: never from a header, a route or a body.
/// </summary>
internal sealed class TenantResolutionMiddleware(RequestDelegate next)
{
    public Task InvokeAsync(HttpContext context, ITenantScope scope)
    {
        if (FromPrincipal(context.User) is { } tenantId)
        {
            scope.Enter(tenantId);
        }

        return next(context);
    }

    /// <summary>The tenant claim of a principal, or null when it has none.</summary>
    public static Guid? FromPrincipal(ClaimsPrincipal? principal) =>
        Guid.TryParse(principal?.FindFirstValue(TenantClaims.Type), out var id) && id != Guid.Empty ? id : null;
}
