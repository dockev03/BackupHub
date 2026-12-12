using System.ComponentModel.DataAnnotations;

namespace BackupHub.Infrastructure.Maintenance;

public sealed class MaintenanceOptions
{
    public const string SectionName = "BackupHub:Maintenance";

    /// <summary>
    /// How often the maintenance pass looks for due deletions, integrity checks and restore tests (07b): 5 minutes by
    /// default. A deletion goes to its agent at most this long after its grace period.
    /// </summary>
    [Range(typeof(TimeSpan), "00:01:00", "1.00:00:00")]
    public TimeSpan PassInterval { get; set; } = TimeSpan.FromMinutes(5);
}
