using System.ComponentModel.DataAnnotations;

namespace BackupHub.Infrastructure.Jobs;

/// <summary>Section <c>BackupHub:Runs</c>: how the server follows the runs of the agents.</summary>
public sealed class RunsOptions
{
    public const string SectionName = "BackupHub:Runs";

    /// <summary>
    /// A running run without news for this long (no event, no heartbeat naming it) is <c>Lost</c> (PROTOCOL.md:
    /// 10 min by default). Late news still ends it. Longer than the agents' heartbeat interval and offline delay.
    /// </summary>
    [Range(typeof(TimeSpan), "00:02:00", "1.00:00:00")]
    public TimeSpan LostAfter { get; set; } = TimeSpan.FromMinutes(10);
}
