using System.Security.Claims;
using BackupHub.Application.Agents;
using BackupHub.Application.Audit;
using BackupHub.Application.Jobs;
using BackupHub.Application.Tenants;
using BackupHub.Domain.Audit;
using BackupHub.Server.Agents;
using BackupHub.Server.Auth;

namespace BackupHub.Server.Jobs;

/// <summary>
/// <c>/api/v1/jobs/{id}/snapshots</c> (07a-1, F21, F24): the snapshots of a job read on its agent, one level of a
/// snapshot's tree, and the comparison of two snapshots. Metadata and paths only, never content (S4). Open to every
/// signed-in user, like the file browser; another tenant's job is not found (S19). Nothing is kept on the server: each
/// request asks the agent, which reads the repository with restic. Browsing is audited per minute, a comparison each time.
/// </summary>
internal static class SnapshotEndpoints
{
    private const int DatabaseMaxLength = 64;
    private const int ProjectMaxLength = 128;

    public static IEndpointRouteBuilder MapSnapshotEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/jobs/{id:guid}/snapshots").RequireAuthorization(AuthSetup.ReaderPolicy);
        group.MapGet(string.Empty, ListAsync);
        group.MapGet("/diff", DiffAsync);
        group.MapGet("/{snapshotId}/tree", BrowseAsync);
        return endpoints;
    }

    private static async Task<IResult> ListAsync(
        Guid id,
        string? kind,
        Guid? instanceId,
        string? database,
        string? project,
        HttpContext context,
        IBackupJobs jobs,
        IAgentCommands commands,
        ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        if (TryCreateFilter(id, kind, instanceId, database, project, out var errors) is not { } request)
        {
            return Results.ValidationProblem(errors);
        }

        if (await jobs.GetAsync(id, cancellationToken) is not { } job)
        {
            return Results.NotFound();
        }

        var result = await commands.ReadSnapshotsAsync(tenant.TenantId, job.AgentId, request, cancellationToken);
        if (result.Reply is not { } reply)
        {
            return Unanswered(context, result.Failure);
        }

        return reply.Status switch
        {
            AgentReplyStatus.Ok when reply.Snapshots is { } list => Results.Ok(new SnapshotListResponse(
                [.. list.Snapshots.Select(ToResponse)], list.Truncated)),

            // No run created the repository yet: the job has no snapshot.
            AgentReplyStatus.NotFound => Results.Ok(new SnapshotListResponse([], false)),
            _ => Refused(context, reply),
        };
    }

    private static async Task<IResult> BrowseAsync(
        Guid id,
        string snapshotId,
        string? path,
        string? pageToken,
        HttpContext context,
        IBackupJobs jobs,
        IAgentCommands commands,
        ITenantContext tenant,
        DirectoryBrowseAuditThrottle auditThrottle,
        IAuditLog audit,
        CancellationToken cancellationToken)
    {
        path = string.IsNullOrEmpty(path) ? "/" : path;
        pageToken ??= string.Empty;
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (!SnapshotRequests.IsSnapshotId(snapshotId))
        {
            errors["snapshotId"] = ["8 to 64 lowercase hexadecimal digits."];
        }

        if (!SnapshotRequests.IsTreePath(path))
        {
            errors["path"] = [$"An absolute path starting with '/', at most {SnapshotRequests.PathMaxLength} characters, no NUL character."];
        }

        if (pageToken.Length > ListDirectoryRequest.PageTokenMaxLength || pageToken.Contains('\0', StringComparison.Ordinal))
        {
            errors["pageToken"] = [$"At most {ListDirectoryRequest.PageTokenMaxLength} characters."];
        }

        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        if (!TryUserId(context, out var userId))
        {
            return Results.Unauthorized();
        }

        if (await jobs.GetAsync(id, cancellationToken) is not { } job)
        {
            return Results.NotFound();
        }

        var result = await commands.ReadSnapshotsAsync(tenant.TenantId, job.AgentId, new ListSnapshotDirectoryRequest(id, snapshotId, path, pageToken), cancellationToken);
        if (result.Reply is not { } reply)
        {
            return Unanswered(context, result.Failure);
        }

        var success = reply.Status == AgentReplyStatus.Ok;
        if (auditThrottle.ShouldWrite(tenant.TenantId, userId, job.AgentId, $"{id:D}:{snapshotId}:{path}", success))
        {
            await audit.WriteAsync(
                new AuditEvent(AuditAction.SnapshotBrowsed, success)
                {
                    UserId = userId,
                    AgentId = job.AgentId,
                    Target = path,
                    Details = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["jobId"] = id.ToString("D"),
                        ["snapshotId"] = snapshotId,
                        ["path"] = path,
                        ["status"] = reply.Status.ToString(),
                    },
                },
                cancellationToken);
        }

        return reply.Status switch
        {
            AgentReplyStatus.Ok when reply.SnapshotDirectory is { } listing => Results.Ok(new DirectoryListingResponse(
                listing.Path,
                [.. listing.Entries.Select(e => new FsEntryResponse(e.Name, e.Type.ToString().ToLowerInvariant(), e.SizeBytes, e.ModifiedAt, e.Readable))],
                listing.NextPageToken)),
            _ => Refused(context, reply),
        };
    }

    private static async Task<IResult> DiffAsync(
        Guid id,
        string? from,
        string? to,
        HttpContext context,
        IBackupJobs jobs,
        IAgentCommands commands,
        ITenantContext tenant,
        IAuditLog audit,
        CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (!SnapshotRequests.IsSnapshotId(from))
        {
            errors["from"] = ["8 to 64 lowercase hexadecimal digits."];
        }

        if (!SnapshotRequests.IsSnapshotId(to))
        {
            errors["to"] = ["8 to 64 lowercase hexadecimal digits."];
        }

        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        if (!TryUserId(context, out var userId))
        {
            return Results.Unauthorized();
        }

        if (await jobs.GetAsync(id, cancellationToken) is not { } job)
        {
            return Results.NotFound();
        }

        var result = await commands.ReadSnapshotsAsync(tenant.TenantId, job.AgentId, new DiffSnapshotsRequest(id, from!, to!), cancellationToken);
        if (result.Reply is not { } reply)
        {
            return Unanswered(context, result.Failure);
        }

        await audit.WriteAsync(
            new AuditEvent(AuditAction.SnapshotsCompared, reply.Status == AgentReplyStatus.Ok)
            {
                UserId = userId,
                AgentId = job.AgentId,
                Target = job.Name,
                Details = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["jobId"] = id.ToString("D"),
                    ["from"] = from!,
                    ["to"] = to!,
                    ["status"] = reply.Status.ToString(),
                },
            },
            cancellationToken);

        return reply.Status switch
        {
            AgentReplyStatus.Ok when reply.Diff is { } diff => Results.Ok(new SnapshotDiffResponse(
                from!,
                to!,
                [.. diff.Changes.Select(c => new SnapshotChangeResponse(c.Path, ChangeName(c.Kind)))],
                diff.Truncated,
                new SnapshotDiffStatistics(
                    diff.ChangedFiles,
                    diff.AddedFiles,
                    diff.AddedDirs,
                    diff.AddedOthers,
                    diff.AddedBytes,
                    diff.RemovedFiles,
                    diff.RemovedDirs,
                    diff.RemovedOthers,
                    diff.RemovedBytes))),
            _ => Refused(context, reply),
        };
    }

    private static ListSnapshotsRequest? TryCreateFilter(Guid id, string? kind, Guid? instanceId, string? database, string? project, out Dictionary<string, string[]> errors)
    {
        errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        SnapshotKindFilter? filter = kind switch
        {
            null or "" or "all" => SnapshotKindFilter.All,
            "paths" => SnapshotKindFilter.Paths,
            "database" => SnapshotKindFilter.Database,
            "compose" => SnapshotKindFilter.Compose,
            _ => null,
        };
        if (filter is null)
        {
            errors["kind"] = ["One of all, paths, database, compose."];
            return null;
        }

        if ((filter == SnapshotKindFilter.Database) != (instanceId is not null))
        {
            errors["instanceId"] = ["Required with kind=database, and only then."];
        }

        if (!string.IsNullOrEmpty(database) && (filter != SnapshotKindFilter.Database || database.Length > DatabaseMaxLength || database.Contains('\0', StringComparison.Ordinal)))
        {
            errors["database"] = [$"Only with kind=database, at most {DatabaseMaxLength} characters."];
        }

        if (!string.IsNullOrEmpty(project) && (filter != SnapshotKindFilter.Compose || project.Length > ProjectMaxLength || project.Contains('\0', StringComparison.Ordinal)))
        {
            errors["project"] = [$"Only with kind=compose, at most {ProjectMaxLength} characters."];
        }

        return errors.Count > 0
            ? null
            : new ListSnapshotsRequest(id, filter.Value, instanceId, string.IsNullOrEmpty(database) ? null : database, string.IsNullOrEmpty(project) ? null : project);
    }

    private static SnapshotResponse ToResponse(SnapshotInfo snapshot) => new(
        snapshot.Id,
        snapshot.Id[..8],
        snapshot.Time,
        snapshot.Hostname,
        snapshot.Paths,
        snapshot.Tags,
        snapshot.Parent,
        snapshot.TotalFilesProcessed,
        snapshot.TotalBytesProcessed,
        snapshot.DataAddedBytes);

    private static string ChangeName(SnapshotChangeKind kind) => kind switch
    {
        SnapshotChangeKind.Added => "added",
        SnapshotChangeKind.Removed => "removed",
        SnapshotChangeKind.Modified => "modified",
        SnapshotChangeKind.TypeChanged => "typeChanged",
        _ => "metadata",
    };

    private static IResult Unanswered(HttpContext context, AgentCommandFailure failure) => failure switch
    {
        AgentCommandFailure.Offline or AgentCommandFailure.Disconnected => Problem(StatusCodes.Status409Conflict, BrowseErrorCodes.AgentOffline, "The agent is offline."),
        AgentCommandFailure.TimedOut => Problem(StatusCodes.Status504GatewayTimeout, BrowseErrorCodes.AgentTimeout, "The agent did not answer in time."),
        AgentCommandFailure.QueueFull => Busy(context),
        _ => Problem(StatusCodes.Status502BadGateway, BrowseErrorCodes.AgentError, "The agent's answer could not be used."),
    };

    /// <summary>A refusal of the agent. Its message has no secret by contract (PROTOCOL.md): it explains a restic failure.</summary>
    private static IResult Refused(HttpContext context, AgentReply reply) => reply.Status switch
    {
        AgentReplyStatus.NotFound => Problem(StatusCodes.Status404NotFound, SnapshotErrorCodes.SnapshotNotFound, "No such snapshot or directory for this job.", reply.Message),
        AgentReplyStatus.Invalid => Problem(StatusCodes.Status400BadRequest, SnapshotErrorCodes.InvalidRequest, "The agent refused this request.", reply.Message),
        AgentReplyStatus.Busy => Busy(context),
        _ => Problem(StatusCodes.Status502BadGateway, BrowseErrorCodes.AgentError, "The agent could not read the repository.", reply.Message),
    };

    private static IResult Busy(HttpContext context)
    {
        context.Response.Headers.RetryAfter = "1";
        return Problem(StatusCodes.Status503ServiceUnavailable, BrowseErrorCodes.AgentBusy, "The agent is busy, try again.");
    }

    private static IResult Problem(int status, string code, string title, string? detail = null) =>
        Results.Problem(
            statusCode: status,
            title: title,
            detail: string.IsNullOrEmpty(detail) ? null : detail,
            extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = code });

    private static bool TryUserId(HttpContext context, out Guid userId) =>
        Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out userId);
}

/// <summary>Stable <c>code</c> of the snapshot endpoints, besides those of the file browser (<c>agent_offline</c>...).</summary>
internal static class SnapshotErrorCodes
{
    public const string SnapshotNotFound = "snapshot_not_found";
    public const string InvalidRequest = "invalid_request";
}

internal sealed record SnapshotListResponse(IReadOnlyList<SnapshotResponse> Snapshots, bool Truncated);

internal sealed record SnapshotResponse(
    string Id,
    string ShortId,
    DateTimeOffset Time,
    string Hostname,
    IReadOnlyList<string> Paths,
    IReadOnlyList<string> Tags,
    string? Parent,
    long? TotalFilesProcessed,
    long? TotalBytesProcessed,
    long? DataAddedBytes);

/// <summary><c>Kind</c>: <c>added</c>, <c>removed</c>, <c>modified</c>, <c>typeChanged</c> or <c>metadata</c>.</summary>
internal sealed record SnapshotChangeResponse(string Path, string Kind);

internal sealed record SnapshotDiffStatistics(
    long ChangedFiles,
    long AddedFiles,
    long AddedDirs,
    long AddedOthers,
    long AddedBytes,
    long RemovedFiles,
    long RemovedDirs,
    long RemovedOthers,
    long RemovedBytes);

internal sealed record SnapshotDiffResponse(
    string From,
    string To,
    IReadOnlyList<SnapshotChangeResponse> Changes,
    bool Truncated,
    SnapshotDiffStatistics Statistics);
