using System.ComponentModel.DataAnnotations;

namespace BackupHub.Infrastructure.Updates;

/// <summary>Section <c>BackupHub:Updates</c>: the agent packages kept by the server and the follow-up of the updates (10b-2).</summary>
public sealed class UpdatesOptions
{
    public const string SectionName = "BackupHub:Updates";

    /// <summary>Folder of the packages; by default <c>&lt;DataDirectory&gt;/updates</c>, set by the server.</summary>
    public string PackageDirectory { get; set; } = string.Empty;

    /// <summary>Largest package accepted (512 MiB by default, as the agent).</summary>
    [Range(1L, 512L * 1024 * 1024)]
    public long MaxPackageBytes { get; set; } = 512L * 1024 * 1024;

    /// <summary>
    /// An update without news for this long fails with <c>timed_out</c>: longer than the agents' longest rollback delay
    /// (60 min) and download. Two hours by default.
    /// </summary>
    [Range(typeof(TimeSpan), "01:10:00", "1.00:00:00")]
    public TimeSpan StaleAfter { get; set; } = TimeSpan.FromHours(2);

    /// <summary>How often the waves of the rollouts are looked at (10b-3); a new rollout wakes the service at once.</summary>
    [Range(typeof(TimeSpan), "00:00:01", "00:05:00")]
    public TimeSpan RolloutInterval { get; set; } = TimeSpan.FromSeconds(10);
}
