using System.ComponentModel.DataAnnotations;

namespace BackupHub.Infrastructure.Jobs;

/// <summary>Section <c>BackupHub:Storage</c>: the measure of the repositories and the quota warning (F13).</summary>
public sealed class StorageOptions
{
    public const string SectionName = "BackupHub:Storage";

    /// <summary>A repository whose last measure is older is measured again when its agent is connected (daily by default).</summary>
    [Range(typeof(TimeSpan), "01:00:00", "7.00:00:00")]
    public TimeSpan StatsInterval { get; set; } = TimeSpan.FromDays(1);

    /// <summary>Use of a destination's account, in percent, from which the UI warns.</summary>
    [Range(50, 99)]
    public int QuotaWarningPercent { get; set; } = 85;
}
