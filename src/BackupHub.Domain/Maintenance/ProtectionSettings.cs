namespace BackupHub.Domain.Maintenance;

/// <summary>
/// The deletion protection of a tenant (07b, F26, SECURITY.md S15): snapshots younger than
/// <see cref="EffectiveMinimumRetentionDays"/> are kept by every retention and refused by every deletion, and a manual
/// deletion waits <see cref="EffectiveDeletionGraceHours"/> before it goes to the agent. A null value keeps the default.
/// Lowering either below its default is the explicit unlock of S15: the API asks for a TOTP code for any change.
/// </summary>
public sealed class ProtectionSettings
{
    public const int DefaultMinimumRetentionDays = 7;
    public const int MinRetentionDays = 1;
    public const int MaxRetentionDays = 365;
    public const int DefaultDeletionGraceHours = 24;
    public const int MinGraceHours = 1;
    public const int MaxGraceHours = 720;

    private ProtectionSettings()
    {
    }

    public Guid TenantId { get; private init; }

    public int? MinimumRetentionDays { get; private set; }

    public int? DeletionGraceHours { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public int EffectiveMinimumRetentionDays => MinimumRetentionDays ?? DefaultMinimumRetentionDays;

    public int EffectiveDeletionGraceHours => DeletionGraceHours ?? DefaultDeletionGraceHours;

    public static bool IsValidMinimumRetention(int days) => days is >= MinRetentionDays and <= MaxRetentionDays;

    public static ProtectionSettings Create(Guid tenantId) => new() { TenantId = tenantId };

    public static bool TryValidate(int? minimumRetentionDays, int? deletionGraceHours, out Dictionary<string, string[]> errors)
    {
        errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (minimumRetentionDays is { } days && !IsValidMinimumRetention(days))
        {
            errors["minimumRetentionDays"] = [$"Between {MinRetentionDays} and {MaxRetentionDays}."];
        }

        if (deletionGraceHours is < MinGraceHours or > MaxGraceHours)
        {
            errors["deletionGraceHours"] = [$"Between {MinGraceHours} and {MaxGraceHours}."];
        }

        return errors.Count == 0;
    }

    /// <summary>True when these values weaken the protection below its defaults (the S15 unlock, audited as such).</summary>
    public static bool Unlocks(int? minimumRetentionDays, int? deletionGraceHours) =>
        minimumRetentionDays < DefaultMinimumRetentionDays || deletionGraceHours < DefaultDeletionGraceHours;

    public void Apply(int? minimumRetentionDays, int? deletionGraceHours, DateTimeOffset now)
    {
        MinimumRetentionDays = minimumRetentionDays;
        DeletionGraceHours = deletionGraceHours;
        UpdatedAt = now.ToUniversalTime();
    }
}
