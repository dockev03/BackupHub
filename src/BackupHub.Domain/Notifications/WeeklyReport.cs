using System.Text.Json.Serialization;

namespace BackupHub.Domain.Notifications;

/// <summary>
/// The weekly report of a tenant (F33): the backups of the period by agent and by job, the space of the destinations, the
/// anomalies, and the actions they call for. Built by the server from its own records; carried by a notification (the
/// event <see cref="NotificationEvent.WeeklyReport"/>), so that the rules choose its channels.
/// </summary>
public sealed record WeeklyReport(
    DateTimeOffset PeriodStart,
    DateTimeOffset PeriodEnd,
    ReportTotals Totals,
    IReadOnlyList<ReportAgent> Agents,
    IReadOnlyList<ReportJob> Jobs,
    IReadOnlyList<ReportDestination> Destinations,
    IReadOnlyList<ReportAnomaly> Anomalies,
    IReadOnlyList<ReportAction> Actions)
{
    /// <summary>The lists are bounded so that the report fits a message: the rest is counted in the totals only.</summary>
    public const int MaxItems = 50;
}

public sealed record ReportTotals(int Agents, int Jobs, int RunsSucceeded, int RunsFailed, long DataAddedBytes, int Anomalies);

/// <param name="Online">Seen within the offline delay of the report (15 minutes).</param>
public sealed record ReportAgent(Guid AgentId, string Name, bool Online, DateTimeOffset? LastSeenAt, int Jobs, int RunsSucceeded, int RunsFailed);

/// <param name="Late">Reported late and not successful since.</param>
public sealed record ReportJob(
    Guid JobId,
    string Name,
    string AgentName,
    bool Enabled,
    int RunsSucceeded,
    int RunsFailed,
    long DataAddedBytes,
    DateTimeOffset? LastSuccessAt,
    bool Late);

/// <param name="StoredBytes">What the repositories of the destination take, by their last measure.</param>
/// <param name="UsedPercent">The account's use by its last measure; null when the backend tells no quota.</param>
public sealed record ReportDestination(Guid DestinationId, string Name, long StoredBytes, int? UsedPercent);

public sealed record ReportAnomaly(Guid JobId, string JobName, AnomalyMetric Metric, long Value, long Usual, double? Ratio, DateTimeOffset DetectedAt);

/// <summary>What the report recommends; the wording is the renderer's, in the instance's language.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ReportActionKind>))]
public enum ReportActionKind
{
    /// <summary>An active agent is not connected.</summary>
    AgentOffline,

    /// <summary>A job failed and had no success in the period.</summary>
    JobFailing,

    /// <summary>A scheduled job is late.</summary>
    JobLate,

    /// <summary>A destination's account is past the tenant's threshold.</summary>
    QuotaNearlyFull,

    /// <summary>A job had an anomaly in the period.</summary>
    CheckAnomaly,
}

/// <param name="Subject">The name of the agent, job or destination concerned.</param>
public sealed record ReportAction(ReportActionKind Kind, string Subject);
