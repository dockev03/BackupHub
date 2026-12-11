namespace BackupHub.Domain.Alerts;

/// <summary>
/// The alert thresholds of a tenant (Settings > Alert thresholds): when a destination's account is called nearly full,
/// and how many periods without success make a scheduled job late. A null value keeps the server's default.
/// </summary>
public sealed class AlertThresholds
{
    public const int QuotaMinPercent = 50;
    public const int QuotaMaxPercent = 99;
    public const int LateFactorMin = 1;
    public const int LateFactorMax = 20;

    private AlertThresholds()
    {
    }

    public Guid TenantId { get; private init; }

    public int? QuotaWarningPercent { get; private set; }

    public int? LateFactor { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public static AlertThresholds Create(Guid tenantId) => new() { TenantId = tenantId };

    public static bool TryValidate(int? quotaWarningPercent, int? lateFactor, out Dictionary<string, string[]> errors)
    {
        errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (quotaWarningPercent is < QuotaMinPercent or > QuotaMaxPercent)
        {
            errors["quotaWarningPercent"] = [$"Between {QuotaMinPercent} and {QuotaMaxPercent}."];
        }

        if (lateFactor is < LateFactorMin or > LateFactorMax)
        {
            errors["lateFactor"] = [$"Between {LateFactorMin} and {LateFactorMax}."];
        }

        return errors.Count == 0;
    }

    public void Apply(int? quotaWarningPercent, int? lateFactor, DateTimeOffset now)
    {
        QuotaWarningPercent = quotaWarningPercent;
        LateFactor = lateFactor;
        UpdatedAt = now.ToUniversalTime();
    }
}
