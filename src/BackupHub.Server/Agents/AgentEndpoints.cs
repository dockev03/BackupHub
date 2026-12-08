using System.Security.Claims;
using BackupHub.Application.Agents;
using BackupHub.Server.Auth;

namespace BackupHub.Server.Agents;

/// <summary><c>/api/v1/agents</c>: actions on the agents of the session's tenant. The list and the detail come in 2d.</summary>
internal static class AgentEndpoints
{
    public static IEndpointRouteBuilder MapAgentEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/agents");
        group.MapPost("/{id:guid}/revoke", RevokeAsync).RequireAuthorization(AuthSetup.AdminPolicy);
        return endpoints;
    }

    /// <summary>
    /// Revokes the agent and its certificates, then closes its stream; it can no longer connect. Revoking a revoked
    /// agent changes nothing. An agent of another tenant is not found (S19).
    /// </summary>
    private static async Task<IResult> RevokeAsync(Guid id, HttpContext context, IAgentRevocation revocation, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
        {
            return Results.Unauthorized();
        }

        var outcome = await revocation.RevokeAsync(id, userId, cancellationToken);
        return outcome == AgentRevocationOutcome.NotFound ? Results.NotFound() : Results.NoContent();
    }
}
