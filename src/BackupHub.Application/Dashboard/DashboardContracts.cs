using BackupHub.Application.Jobs;

namespace BackupHub.Application.Dashboard;

/// <summary>The four figures of the header. The <c>...Previous</c> values are those of the period before, for the badges.</summary>
/// <param name="Backups24h">Runs started in the last 24 hours that succeeded.</param>
/// <param name="Failures24h">Runs started in the last 24 hours that failed or were lost.</param>
/// <param name="ProtectedBytes">What the repositories hold now (their last measure); null before any measure.</param>
/// <param name="ProtectedBytes7dAgo">The same sum as of seven days ago; null when there was no measure then.</param>
public sealed record DashboardKpisDto(
    int AgentsOnline,
    int AgentsTotal,
    int Backups24h,
    int Backups24hPrevious,
    int Failures24h,
    int Failures24hPrevious,
    long? ProtectedBytes,
    long? ProtectedBytes7dAgo);

/// <summary>Active agents of one platform (<c>linux</c>, <c>windows</c>, <c>macos</c>...).</summary>
public sealed record PlatformCountDto(string Os, int Total, int Online);

/// <summary>Database instances of the active agents (06e); <c>Online</c> counts those whose agent is connected.</summary>
public sealed record DatabaseCountDto(int Total, int Online);

public sealed record LastFailureDto(Guid RunId, Guid JobId, string JobName, string AgentName, DateTimeOffset At, string? Message);

/// <summary>Success rate of the last 7 days: succeeded over succeeded, failed and lost runs (cancelled ones do not count).</summary>
/// <param name="SuccessRate7d">In percent, one decimal; null when no run ended in the period.</param>
public sealed record DashboardHealthDto(
    int Succeeded7d,
    int Failed7d,
    double? SuccessRate7d,
    IReadOnlyList<PlatformCountDto> Platforms,
    DatabaseCountDto Databases,
    LastFailureDto? LastFailure,
    IntegrityHealthDto? Integrity = null);

/// <summary>
/// The repositories by what their last finished integrity check says (07b, F20): <c>Healthy</c>, <c>Damaged</c>,
/// <c>Failed</c> (the check could not run) or <c>Unknown</c> (never checked, or not initialized yet).
/// </summary>
public sealed record IntegrityHealthDto(int Healthy, int Damaged, int Failed, int Unknown);

/// <summary>
/// Something to look at. <c>Kind</c>: <c>jobFailed</c>, <c>jobLate</c>, <c>agentOffline</c>, <c>certificateExpiring</c>,
/// <c>quotaWarning</c>, <c>repositoryDamaged</c> (07b, named after its agent) or <c>restoreTestFailed</c> (07b); <c>Severity</c>: <c>danger</c> or <c>warning</c>. <c>Since</c> is when it started (last success,
/// last sight, failure), <c>ExpiresAt</c> the certificate's end, <c>Percent</c> the use of a destination's account.
/// </summary>
public sealed record AttentionDto(
    string Kind,
    string Severity,
    string Name,
    Guid? JobId,
    Guid? AgentId,
    Guid? DestinationId,
    DateTimeOffset? Since,
    DateTimeOffset? ExpiresAt,
    double? Percent);

/// <summary>What the repositories of an agent hold (their last measure).</summary>
public sealed record AgentStorageDto(Guid AgentId, string AgentName, long StoredBytes);

/// <summary>Data added by the runs that ended on a UTC day.</summary>
public sealed record VolumeDayDto(DateOnly Day, long DataAddedBytes, int Runs);

/// <summary>The planned runs of one UTC hour; <c>ExpectedBytes</c> is the sum of what each job added on average lately.</summary>
public sealed record UpcomingSlotDto(DateTimeOffset HourStart, int Runs, long ExpectedBytes);

public sealed record UpcomingRunDto(Guid JobId, string JobName, string AgentName, DateTimeOffset At, long ExpectedBytes);

/// <param name="Days">How many days ahead <c>Slots</c> covers.</param>
/// <param name="Next">The first runs planned, soonest first.</param>
public sealed record UpcomingDto(int Days, IReadOnlyList<UpcomingSlotDto> Slots, IReadOnlyList<UpcomingRunDto> Next);

/// <summary>Everything the dashboard shows, in one answer (UI.md). Recent runs come from the runs list.</summary>
public sealed record DashboardDto(
    DateTimeOffset GeneratedAt,
    DashboardKpisDto Kpis,
    DashboardHealthDto Health,
    int RunningRuns,
    IReadOnlyList<AttentionDto> Attention,
    StorageOverviewDto Storage,
    IReadOnlyList<AgentStorageDto> StorageByAgent,
    IReadOnlyList<VolumeDayDto> Volume,
    UpcomingDto Upcoming);

/// <summary>The dashboard of the tenant in scope (S19), as of a moment (the server's clock in production).</summary>
public interface IDashboard
{
    Task<DashboardDto> GetAsync(DateTimeOffset now, CancellationToken cancellationToken);
}
