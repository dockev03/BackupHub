using BackupHub.Domain.Audit;

namespace BackupHub.Application.Audit;

/// <summary>An event to record. The source IP and the time are filled in by the log.</summary>
public sealed record AuditEvent(AuditAction Action, bool Success)
{
    public Guid? UserId { get; init; }

    public Guid? AgentId { get; init; }

    public string? Target { get; init; }

    /// <summary>String values only, never a secret.</summary>
    public IReadOnlyDictionary<string, string>? Details { get; init; }
}

/// <summary>Writes to the append-only audit log.</summary>
public interface IAuditLog
{
    Task WriteAsync(AuditEvent auditEvent, CancellationToken cancellationToken);
}

/// <summary>Where the current action comes from (the HTTP request in the server).</summary>
public interface IAuditSource
{
    /// <summary>Client IP address, already resolved through the trusted proxies only.</summary>
    string? SourceIp { get; }
}

/// <summary>Filters of the audit list. Pages start at 1.</summary>
public sealed record AuditFilter(
    int Page = 1,
    int PageSize = AuditFilter.DefaultPageSize,
    AuditAction? Action = null,
    bool? Success = null,
    DateTimeOffset? From = null,
    DateTimeOffset? To = null)
{
    public const int DefaultPageSize = 50;
    public const int MaxPageSize = 200;
}

public sealed record AuditEntryDto(
    Guid Id,
    DateTimeOffset Timestamp,
    Guid? UserId,
    string? UserName,
    Guid? AgentId,
    AuditAction Action,
    string? Target,
    string? SourceIp,
    bool Success,
    IReadOnlyDictionary<string, string> Details);

public sealed record PagedResult<T>(IReadOnlyList<T> Items, int Page, int PageSize, int TotalCount);

/// <summary>Reads the audit log, newest first.</summary>
public interface IAuditQuery
{
    Task<PagedResult<AuditEntryDto>> ListAsync(AuditFilter filter, CancellationToken cancellationToken);
}
