using System.Security.Claims;
using BackupHub.Application.Databases;
using BackupHub.Domain.Databases;
using BackupHub.Server.Auth;

namespace BackupHub.Server.Databases;

/// <summary>
/// <c>/api/v1/databases</c>: the database instances of the agents (F01). Reading is open to every signed-in user,
/// changes are for administrators and audited; another tenant's instance or agent is not found (S19). A password is
/// accepted, never returned: the responses only say whether one is stored (S9).
/// </summary>
internal static class DatabaseEndpoints
{
    private const string Prefix = "/api/v1/databases";

    public static IEndpointRouteBuilder MapDatabaseEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup(Prefix);
        group.MapGet(string.Empty, ListAsync).RequireAuthorization(AuthSetup.ReaderPolicy);
        group.MapGet("/{id:guid}", GetAsync).RequireAuthorization(AuthSetup.ReaderPolicy);
        group.MapPost(string.Empty, CreateAsync).RequireAuthorization(AuthSetup.AdminPolicy);
        group.MapPost("/from-discovery", CreateFromDiscoveryAsync).RequireAuthorization(AuthSetup.AdminPolicy);
        group.MapPut("/{id:guid}", UpdateAsync).RequireAuthorization(AuthSetup.AdminPolicy);
        group.MapDelete("/{id:guid}", DeleteAsync).RequireAuthorization(AuthSetup.AdminPolicy);
        return endpoints;
    }

    private static async Task<IResult> ListAsync(Guid? agentId, IDatabaseInstances instances, CancellationToken cancellationToken) =>
        Results.Ok((await instances.ListAsync(agentId, cancellationToken)).Select(ToResponse));

    private static async Task<IResult> GetAsync(Guid id, IDatabaseInstances instances, CancellationToken cancellationToken) =>
        await instances.GetAsync(id, cancellationToken) is { } instance ? Results.Ok(ToResponse(instance)) : Results.NotFound();

    private static async Task<IResult> CreateAsync(CreateDatabaseInstanceRequest? request, HttpContext context, IDatabaseInstances instances, CancellationToken cancellationToken)
    {
        if (request?.AgentId is not { } agentId || agentId == Guid.Empty)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["agentId"] = ["The agent is required."] });
        }

        if (!TryUserId(context, out var userId))
        {
            return Results.Unauthorized();
        }

        var input = new DatabaseInstanceInput(
            request.Name, request.Engine, request.Mode, request.ContainerId, request.ComposeProject, request.Host, request.Port, request.Username,
            request.CredentialsFromContainer ?? false, request.Password, FilePath: request.FilePath);
        var result = await instances.CreateAsync(agentId, input, userId, cancellationToken);
        return result.Outcome == DatabaseInstanceOutcome.Done
            ? Results.Created($"{Prefix}/{result.Instance!.Id}", ToResponse(result.Instance))
            : Refused(result);
    }

    private static async Task<IResult> CreateFromDiscoveryAsync(CreateFromDiscoveryRequest? request, HttpContext context, IDatabaseInstances instances, CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (request?.AgentId is not { } agentId || agentId == Guid.Empty)
        {
            errors["agentId"] = ["The agent is required."];
        }

        if (string.IsNullOrEmpty(request?.ContainerId))
        {
            errors["containerId"] = ["The container is required."];
        }

        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        if (!TryUserId(context, out var userId))
        {
            return Results.Unauthorized();
        }

        var result = await instances.CreateFromDiscoveryAsync(request!.AgentId!.Value, request.ContainerId, request.Name, userId, cancellationToken);
        return result.Outcome == DatabaseInstanceOutcome.Done
            ? Results.Created($"{Prefix}/{result.Instance!.Id}", ToResponse(result.Instance))
            : Refused(result);
    }

    private static async Task<IResult> UpdateAsync(Guid id, UpdateDatabaseInstanceRequest? request, HttpContext context, IDatabaseInstances instances, CancellationToken cancellationToken)
    {
        if (!TryUserId(context, out var userId))
        {
            return Results.Unauthorized();
        }

        var input = new DatabaseInstanceInput(
            request?.Name, request?.Engine, request?.Mode, request?.ContainerId, request?.ComposeProject, request?.Host, request?.Port, request?.Username,
            request?.CredentialsFromContainer ?? false, request?.Password, request?.RemovePassword ?? false, request?.FilePath);
        var result = await instances.UpdateAsync(id, input, userId, cancellationToken);
        return result.Outcome == DatabaseInstanceOutcome.Done ? Results.Ok(ToResponse(result.Instance!)) : Refused(result);
    }

    private static async Task<IResult> DeleteAsync(Guid id, HttpContext context, IDatabaseInstances instances, CancellationToken cancellationToken)
    {
        if (!TryUserId(context, out var userId))
        {
            return Results.Unauthorized();
        }

        var result = await instances.DeleteAsync(id, userId, cancellationToken);
        return result.Outcome == DatabaseInstanceOutcome.Done ? Results.NoContent() : Refused(result);
    }

    private static IResult Refused(DatabaseInstanceResult result) => result.Outcome switch
    {
        DatabaseInstanceOutcome.NotFound => Results.NotFound(),
        DatabaseInstanceOutcome.Invalid => Results.ValidationProblem(new Dictionary<string, string[]>(result.Errors ?? new Dictionary<string, string[]>())),
        DatabaseInstanceOutcome.DuplicateName => Problem(StatusCodes.Status409Conflict, DatabaseErrorCodes.NameTaken, "Another database instance of this agent has this name."),
        DatabaseInstanceOutcome.AgentNotFound => Problem(StatusCodes.Status404NotFound, DatabaseErrorCodes.AgentNotFound, "No such agent."),
        DatabaseInstanceOutcome.AgentRevoked => Problem(StatusCodes.Status409Conflict, DatabaseErrorCodes.AgentRevoked, "The agent is revoked."),
        DatabaseInstanceOutcome.ContainerNotDiscovered => Problem(
            StatusCodes.Status409Conflict, DatabaseErrorCodes.ContainerNotDiscovered, "The container is not in the agent's last Docker discovery: run a discovery first."),
        DatabaseInstanceOutcome.EngineNotSupported => Problem(
            StatusCodes.Status409Conflict, DatabaseErrorCodes.EngineNotSupported, "The container's engine cannot be backed up yet."),
        DatabaseInstanceOutcome.InUse => Results.Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: "Jobs use this database instance: remove it from their sources first.",
            extensions: new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["code"] = DatabaseErrorCodes.InUse,
                ["jobs"] = result.Errors?.GetValueOrDefault("jobs") ?? [],
            }),
        _ => Results.BadRequest(),
    };

    private static DatabaseInstanceResponse ToResponse(DatabaseInstanceDto instance) => new(
        instance.Id,
        instance.AgentId,
        instance.Name,
        DatabaseNames.EngineName(instance.Engine),
        DatabaseNames.ModeName(instance.Mode),
        instance.ContainerId,
        instance.ComposeProject,
        instance.Host,
        instance.Port,
        instance.Username,
        instance.CredentialsFromContainer,
        instance.HasStoredPassword,
        instance.FilePath,
        instance.CreatedAt,
        instance.UpdatedAt);

    private static IResult Problem(int status, string code, string title) =>
        Results.Problem(statusCode: status, title: title, extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = code });

    private static bool TryUserId(HttpContext context, out Guid userId) =>
        Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out userId);
}

/// <param name="Engine"><c>mariadb</c>, <c>mysql</c>, <c>postgresql</c>, <c>mongodb</c>, <c>redis</c> or <c>sqlite</c>.</param>
/// <param name="Mode"><c>dockerContainer</c>, <c>local</c> or <c>remote</c> (<c>local</c> only for <c>sqlite</c>).</param>
/// <param name="Password">Stored encrypted; never returned.</param>
/// <param name="FilePath">SQLite only: the absolute path of the database file on the agent's host.</param>
internal sealed record CreateDatabaseInstanceRequest(
    Guid? AgentId,
    string? Name,
    string? Engine,
    string? Mode,
    string? ContainerId,
    string? ComposeProject,
    string? Host,
    int? Port,
    string? Username,
    bool? CredentialsFromContainer,
    string? Password,
    string? FilePath = null);

/// <summary>Every field replaces the current one, except the password: absent keeps it, <c>RemovePassword</c> drops it.</summary>
internal sealed record UpdateDatabaseInstanceRequest(
    string? Name,
    string? Engine,
    string? Mode,
    string? ContainerId,
    string? ComposeProject,
    string? Host,
    int? Port,
    string? Username,
    bool? CredentialsFromContainer,
    string? Password,
    bool? RemovePassword,
    string? FilePath = null);

/// <param name="Name">Absent: the container's name.</param>
internal sealed record CreateFromDiscoveryRequest(Guid? AgentId, string? ContainerId, string? Name);

/// <summary>Never the password: <c>HasStoredPassword</c> says whether the server keeps one.</summary>
internal sealed record DatabaseInstanceResponse(
    Guid Id,
    Guid AgentId,
    string Name,
    string Engine,
    string Mode,
    string? ContainerId,
    string? ComposeProject,
    string? Host,
    int? Port,
    string? Username,
    bool CredentialsFromContainer,
    bool HasStoredPassword,
    string? FilePath,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

internal static class DatabaseErrorCodes
{
    public const string NameTaken = "name_taken";
    public const string AgentNotFound = "agent_not_found";
    public const string AgentRevoked = "agent_revoked";
    public const string ContainerNotDiscovered = "container_not_discovered";
    public const string EngineNotSupported = "engine_not_supported";
    public const string InUse = "database_instance_in_use";
}
