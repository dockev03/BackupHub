namespace BackupHub.Application.Jobs;

/// <summary>The last measure of one repository (F13); the figures are null until a first measure.</summary>
public sealed record RepositoryStorageDto(
    Guid RepositoryId,
    Guid AgentId,
    string Path,
    DateTimeOffset? CollectedAt,
    long? StoredBytes,
    long? UncompressedBytes,
    long? SnapshotCount);

/// <summary>One day of the trend: what the destination's repositories took, and the account's use when known.</summary>
public sealed record StoragePointDto(DateOnly Day, long StoredBytes, long? QuotaUsedBytes);

/// <summary>
/// The space of one destination (F13): the sum of the last measure of each of its repositories, and the account's quota
/// from the latest measure that reported one (Google Drive: the whole account, as the Google console shows it).
/// <c>Warning</c> is set when the use reaches the threshold.
/// </summary>
public sealed record DestinationStorageDto(
    Guid DestinationId,
    string Name,
    long StoredBytes,
    long? QuotaTotalBytes,
    long? QuotaUsedBytes,
    long? QuotaFreeBytes,
    long? QuotaTrashedBytes,
    double? UsedPercent,
    bool Warning,
    DateTimeOffset? CollectedAt,
    IReadOnlyList<RepositoryStorageDto> Repositories,
    IReadOnlyList<StoragePointDto> Trend);

/// <param name="WarningPercent">The threshold of the warning (<c>BackupHub:Storage:QuotaWarningPercent</c>).</param>
/// <param name="TrendDays">How many days <c>Trend</c> covers.</param>
public sealed record StorageOverviewDto(int WarningPercent, int TrendDays, IReadOnlyList<DestinationStorageDto> Destinations);

public enum StatsRefreshOutcome
{
    /// <summary>The measure was asked for; it arrives once the agent has answered.</summary>
    Requested,
    NotFound,

    /// <summary>No run created the repository yet: there is nothing to measure.</summary>
    NotInitialized,

    /// <summary>The repository's agent is not connected.</summary>
    AgentOffline,

    /// <summary>No job uses the repository any more: the agent could not get its secrets.</summary>
    NoJob,
}

/// <summary>Space used and quotas of the tenant in scope (S19).</summary>
public interface IStorageStats
{
    Task<StorageOverviewDto> GetOverviewAsync(CancellationToken cancellationToken);

    /// <summary>Asks the repository's agent for a measure now; audited.</summary>
    Task<StatsRefreshOutcome> RefreshAsync(Guid repositoryId, Guid userId, CancellationToken cancellationToken);
}

/// <summary>Asks for the measure of a job's repository, out of the request (after a prune, on demand).</summary>
public interface IRepositoryStatsRequests
{
    void Request(Guid tenantId, Guid jobId);
}
