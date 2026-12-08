using System.Security.Claims;
using BackupHub.Application.Agents;
using BackupHub.Domain.Agents;
using BackupHub.Infrastructure.Agents;
using BackupHub.Server.Auth;
using Microsoft.Extensions.Options;

namespace BackupHub.Server.Agents;

/// <summary><c>/api/v1/enrollment-tokens</c>: administrators create and list enrollment tokens.</summary>
internal static class EnrollmentTokenEndpoints
{
    public static IEndpointRouteBuilder MapEnrollmentTokenEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/enrollment-tokens").RequireAuthorization(AuthSetup.AdminPolicy);
        group.MapPost(string.Empty, CreateAsync);
        group.MapGet(string.Empty, ListAsync);
        return endpoints;
    }

    private static async Task<IResult> CreateAsync(
        CreateEnrollmentTokenRequest? request,
        HttpContext context,
        IEnrollmentTokens tokens,
        IOptions<AgentsOptions> agents,
        CancellationToken cancellationToken)
    {
        var label = request?.Label?.Trim();
        if (label is { Length: > EnrollmentToken.LabelMaxLength })
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["label"] = [$"At most {EnrollmentToken.LabelMaxLength} characters."],
            });
        }

        if (!Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
        {
            return Results.Unauthorized();
        }

        var created = await tokens.CreateAsync(label, userId, cancellationToken);
        // The clear token is in this response only: no cache may keep it.
        context.Response.Headers.CacheControl = "no-store";
        return Results.Created(
            $"/api/v1/enrollment-tokens/{created.Id}",
            new CreatedEnrollmentTokenResponse(created.Id, created.Token, created.Label, created.ExpiresAt, created.CaFingerprint, agents.Value.Port));
    }

    private static async Task<IResult> ListAsync(IEnrollmentTokens tokens, CancellationToken cancellationToken) =>
        Results.Ok(await tokens.ListAsync(cancellationToken));
}

internal sealed record CreateEnrollmentTokenRequest(string? Label);

/// <param name="AgentsPort">Port of the agents channel, for the installation command.</param>
internal sealed record CreatedEnrollmentTokenResponse(Guid Id, string Token, string Label, DateTimeOffset ExpiresAt, string CaFingerprint, int AgentsPort);
