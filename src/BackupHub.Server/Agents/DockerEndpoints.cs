using System.Security.Claims;
using BackupHub.Application.Agents;
using BackupHub.Domain.Databases;
using BackupHub.Server.Auth;

namespace BackupHub.Server.Agents;

/// <summary>
/// <c>/api/v1/agents/{id}/docker</c>: the Docker discovery of an agent (F02). Reading the last one is open to every
/// signed-in user; asking the agent again is for administrators, audited. The agent answers only when its local
/// configuration enables Docker (S10), and never with the value of a container's environment variable (S9).
/// </summary>
internal static class DockerEndpoints
{
    public static IEndpointRouteBuilder MapDockerEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/agents/{id:guid}/docker");
        group.MapGet(string.Empty, GetAsync).RequireAuthorization(AuthSetup.ReaderPolicy);
        group.MapPost("/discover", DiscoverAsync).RequireAuthorization(AuthSetup.AdminPolicy);
        return endpoints;
    }

    private static async Task<IResult> GetAsync(Guid id, IAgentDirectory directory, IDockerDiscoveries discoveries, CancellationToken cancellationToken)
    {
        if (await directory.GetAsync(id, cancellationToken) is null)
        {
            return Results.NotFound();
        }

        return await discoveries.GetAsync(id, cancellationToken) is { } discovery
            ? Results.Ok(ToResponse(discovery))
            : Problem(StatusCodes.Status404NotFound, DockerErrorCodes.NotDiscovered, "This agent has not been asked for its Docker discovery yet.");
    }

    private static async Task<IResult> DiscoverAsync(Guid id, HttpContext context, IDockerDiscoveries discoveries, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
        {
            return Results.Unauthorized();
        }

        var result = await discoveries.DiscoverAsync(id, userId, cancellationToken);
        switch (result.Outcome)
        {
            case DockerDiscoveryOutcome.Discovered:
                return Results.Ok(ToResponse(result.Discovery!));
            case DockerDiscoveryOutcome.AgentNotFound:
                return Results.NotFound();
            case DockerDiscoveryOutcome.AgentOffline:
                return Problem(StatusCodes.Status409Conflict, BrowseErrorCodes.AgentOffline, "The agent is offline.");
            case DockerDiscoveryOutcome.DockerDisabled:
                return Problem(StatusCodes.Status409Conflict, DockerErrorCodes.DockerDisabled, "The Docker integration is disabled in the agent's configuration (docker.enabled).");
            case DockerDiscoveryOutcome.AgentTimeout:
                return Problem(StatusCodes.Status504GatewayTimeout, BrowseErrorCodes.AgentTimeout, "The agent did not answer in time.");
            case DockerDiscoveryOutcome.AgentBusy:
                context.Response.Headers.RetryAfter = "5";
                return Problem(StatusCodes.Status503ServiceUnavailable, BrowseErrorCodes.AgentBusy, "The agent is busy, try again.");
            case DockerDiscoveryOutcome.DockerFailed:
                return Problem(StatusCodes.Status502BadGateway, DockerErrorCodes.DockerError, "Docker could not be queried on the agent.", result.Message);
            default:
                return Problem(StatusCodes.Status502BadGateway, BrowseErrorCodes.AgentError, "The agent's answer could not be used.");
        }
    }

    private static IResult Problem(int status, string code, string title, string? detail = null) =>
        Results.Problem(
            statusCode: status,
            title: title,
            detail: string.IsNullOrEmpty(detail) ? null : detail,
            extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = code });

    private static DockerDiscoveryResponse ToResponse(DockerDiscoveryDto discovery) => new(
        discovery.AgentId,
        discovery.CollectedAt,
        discovery.DockerVersion,
        discovery.Truncated,
        [.. discovery.Containers.Select(c => new DockerContainerResponse(
            c.ContainerId, c.Name, c.Image, EngineName(c.Engine), c.EngineVersion, c.ComposeProject, c.Port, c.HasCredentials))],
        [.. discovery.Projects.Select(p => new DockerProjectResponse(p.Name, p.WorkingDir, p.RunningContainers))]);

    /// <summary>The API's names of the engines, the ones the later database instances use.</summary>
    internal static string EngineName(DatabaseEngine engine) => engine switch
    {
        DatabaseEngine.MariaDb => "mariadb",
        DatabaseEngine.MySql => "mysql",
        DatabaseEngine.PostgreSql => "postgresql",
        DatabaseEngine.MongoDb => "mongodb",
        DatabaseEngine.Redis => "redis",
        _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, "Unknown engine."),
    };
}

internal static class DockerErrorCodes
{
    public const string NotDiscovered = "not_discovered";
    public const string DockerDisabled = "docker_disabled";
    public const string DockerError = "docker_error";
}

internal sealed record DockerDiscoveryResponse(
    Guid AgentId,
    DateTimeOffset CollectedAt,
    string DockerVersion,
    bool Truncated,
    IReadOnlyList<DockerContainerResponse> Containers,
    IReadOnlyList<DockerProjectResponse> Projects);

/// <summary><c>Engine</c>: <c>mariadb</c>, <c>mysql</c>, <c>postgresql</c>, <c>mongodb</c> or <c>redis</c>.</summary>
internal sealed record DockerContainerResponse(
    string ContainerId,
    string Name,
    string Image,
    string Engine,
    string? EngineVersion,
    string? ComposeProject,
    int Port,
    bool HasCredentials);

internal sealed record DockerProjectResponse(string Name, string? WorkingDir, int RunningContainers);
