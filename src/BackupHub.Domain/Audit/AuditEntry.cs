using System.Text.Json;

namespace BackupHub.Domain.Audit;

/// <summary>
/// One line of the append-only audit log (DATA-MODEL.md, SECURITY.md S7). Never updated nor deleted by the
/// application; the database refuses it as well. <see cref="Details"/> must never hold a secret.
/// </summary>
public sealed class AuditEntry
{
    public const int TargetMaxLength = 256;
    public const int SourceIpMaxLength = 64;

    private AuditEntry()
    {
    }

    public Guid Id { get; private init; }

    /// <summary>UTC.</summary>
    public DateTimeOffset Timestamp { get; private init; }

    /// <summary>Acting user, if known. Not a foreign key: the entry outlives the account.</summary>
    public Guid? UserId { get; private init; }

    public Guid? AgentId { get; private init; }

    /// <summary>Owning tenant; null for a platform event (plain HTTP startup, unknown user), shown to the default tenant in v1.</summary>
    public Guid? TenantId { get; private init; }

    public AuditAction Action { get; private init; }

    /// <summary>What the action applies to (user name, agent, job...), truncated to <see cref="TargetMaxLength"/>.</summary>
    public string? Target { get; private init; }

    public string? SourceIp { get; private init; }

    public bool Success { get; private init; }

    /// <summary>JSON object of string values, or null.</summary>
    public string? Details { get; private init; }

    public static AuditEntry Create(
        DateTimeOffset timestamp,
        AuditAction action,
        bool success,
        Guid? userId = null,
        Guid? agentId = null,
        string? target = null,
        string? sourceIp = null,
        IReadOnlyDictionary<string, string>? details = null,
        Guid? tenantId = null)
    {
        if (!Enum.IsDefined(action))
        {
            throw new ArgumentOutOfRangeException(nameof(action), action, "Unknown audit action.");
        }

        return new AuditEntry
        {
            Id = Guid.CreateVersion7(timestamp),
            Timestamp = timestamp.ToUniversalTime(),
            UserId = userId,
            AgentId = agentId,
            TenantId = tenantId,
            Action = action,
            Target = Truncate(target, TargetMaxLength),
            SourceIp = Truncate(sourceIp, SourceIpMaxLength),
            Success = success,
            Details = details is null || details.Count == 0 ? null : JsonSerializer.Serialize(details),
        };
    }

    /// <summary>Reads <see cref="Details"/> back.</summary>
    public IReadOnlyDictionary<string, string> GetDetails() =>
        Details is null
            ? new Dictionary<string, string>()
            : JsonSerializer.Deserialize<Dictionary<string, string>>(Details) ?? [];

    private static string? Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        return value.Length <= maxLength ? value : value[..maxLength];
    }
}
