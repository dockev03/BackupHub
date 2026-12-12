namespace BackupHub.Domain.Maintenance;

/// <summary>How the maintenance pass checks a repository (07b, F20).</summary>
/// <param name="SubsetPercent">Share of the data read by a periodic check: 0 (structure only) to 100.</param>
/// <param name="FullMonthly">The first periodic check of each calendar month (UTC) reads all the data.</param>
public sealed record IntegritySettings(bool Enabled, int IntervalDays, int SubsetPercent, bool FullMonthly)
{
    public const int DefaultIntervalDays = 7;

    public const int DefaultSubsetPercent = 5;

    public static readonly IntegritySettings Default = new(true, DefaultIntervalDays, DefaultSubsetPercent, false);

    public static bool TryValidate(int intervalDays, int subsetPercent, out Dictionary<string, string[]> errors)
    {
        errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (!MaintenanceSchedule.IsValidInterval(intervalDays))
        {
            errors["intervalDays"] = [$"Between {MaintenanceSchedule.MinIntervalDays} and {MaintenanceSchedule.MaxIntervalDays}."];
        }

        if (!IntegrityCheck.IsValidPercent(subsetPercent))
        {
            errors["subsetPercent"] = ["Between 0 and 100."];
        }

        return errors.Count == 0;
    }

    /// <summary>
    /// The share of the data the next periodic check reads: all of it when <see cref="FullMonthly"/> and no successful
    /// full check was asked this month (UTC), otherwise <see cref="SubsetPercent"/>.
    /// </summary>
    public int PercentFor(DateTimeOffset? lastFullSuccessAt, DateTimeOffset now)
    {
        if (!FullMonthly)
        {
            return SubsetPercent;
        }

        var month = now.ToUniversalTime();
        return lastFullSuccessAt is { } last && last.ToUniversalTime().Year == month.Year && last.ToUniversalTime().Month == month.Month
            ? SubsetPercent
            : 100;
    }
}
