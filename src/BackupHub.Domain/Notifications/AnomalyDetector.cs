using System.Text.Json.Serialization;

namespace BackupHub.Domain.Notifications;

/// <summary>What an anomaly is about (F35).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AnomalyMetric>))]
public enum AnomalyMetric
{
    /// <summary>The volume a backup added to the repository: a sudden rise may be files encrypted en masse.</summary>
    DataAdded,

    Duration,
}

/// <summary>The figures of one successful backup; null when the agent did not report them.</summary>
public sealed record RunSample(long? DataAddedBytes, long? DurationMs);

/// <summary>A figure far above the habit of the job.</summary>
/// <param name="Usual">The median of the reference runs.</param>
/// <param name="Ratio">How many times the usual value, one decimal; null when the usual value is zero.</param>
public sealed record AnomalyFinding(AnomalyMetric Metric, long Value, long Usual, double? Ratio);

/// <summary>
/// Detects an unusual backup (F35). The reference of a job is the median and the median absolute deviation (MAD) of the
/// volume added and of the duration over its last successful runs (20 at most, 5 at least). A run is unusual when a
/// figure exceeds the median by more than <c>factor</c> times the deviation. Only a rise is reported: a backup that adds
/// less, or runs faster, than usual is not a danger. A stable history has a deviation close to zero, so the deviation
/// is floored (a tenth of the median, and 16 MiB or one minute): a few bytes more than usual are not an anomaly.
/// </summary>
public static class AnomalyDetector
{
    public const int HistorySize = 20;
    public const int MinHistory = 5;
    public const int DefaultFactor = 5;
    public const int MinFactor = 2;
    public const int MaxFactor = 20;

    /// <summary>The smallest deviation of the volume added: 16 MiB.</summary>
    public const long MinDataAddedScale = 16L * 1024 * 1024;

    /// <summary>The smallest deviation of the duration: one minute.</summary>
    public const long MinDurationScaleMs = 60_000;

    /// <summary>The smallest deviation relative to the median.</summary>
    public const double MinRelativeScale = 0.1;

    /// <param name="history">The previous successful runs of the job, the newest first; only the first <see cref="HistorySize"/> count.</param>
    /// <returns>The unusual figures of <paramref name="current"/>, the volume first; empty below <see cref="MinHistory"/> runs.</returns>
    public static IReadOnlyList<AnomalyFinding> Detect(IReadOnlyList<RunSample> history, RunSample current, int factor = DefaultFactor)
    {
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(current);
        ArgumentOutOfRangeException.ThrowIfLessThan(factor, MinFactor);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(factor, MaxFactor);
        var reference = history.Take(HistorySize).ToList();
        var findings = new List<AnomalyFinding>(2);
        Check(AnomalyMetric.DataAdded, current.DataAddedBytes, reference.Select(r => r.DataAddedBytes), MinDataAddedScale);
        Check(AnomalyMetric.Duration, current.DurationMs, reference.Select(r => r.DurationMs), MinDurationScaleMs);
        return findings;

        void Check(AnomalyMetric metric, long? value, IEnumerable<long?> past, long minScale)
        {
            var values = past.Where(v => v is >= 0).Select(v => (double)v!.Value).ToList();
            if (value is not ({ } observed and >= 0) || values.Count < MinHistory)
            {
                return;
            }

            var median = Median(values);
            var deviation = Median([.. values.Select(v => Math.Abs(v - median))]);
            var scale = Math.Max(deviation, Math.Max(MinRelativeScale * median, minScale));
            if (observed > median + (factor * scale))
            {
                var usual = (long)Math.Round(median);
                findings.Add(new AnomalyFinding(metric, observed, usual, usual > 0 ? Math.Round(observed / median, 1) : null));
            }
        }
    }

    private static double Median(List<double> values)
    {
        values.Sort();
        var middle = values.Count / 2;
        return values.Count % 2 == 1 ? values[middle] : (values[middle - 1] + values[middle]) / 2;
    }
}

/// <summary>
/// An unusual backup found by <see cref="AnomalyDetector"/>, kept for the weekly report and the job's page. One per run
/// and figure; the run's history stays when the job is deleted.
/// </summary>
public sealed class JobAnomaly
{
    private JobAnomaly()
    {
    }

    public Guid Id { get; private init; }

    public Guid TenantId { get; private init; }

    public Guid JobId { get; private init; }

    public Guid RunId { get; private init; }

    public Guid AgentId { get; private init; }

    public AnomalyMetric Metric { get; private init; }

    public long Value { get; private init; }

    public long Usual { get; private init; }

    public double? Ratio { get; private init; }

    public DateTimeOffset DetectedAt { get; private init; }

    public static JobAnomaly Create(Guid id, Guid jobId, Guid runId, Guid agentId, AnomalyFinding finding, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(finding);
        return new JobAnomaly
        {
            Id = id,
            JobId = jobId,
            RunId = runId,
            AgentId = agentId,
            Metric = finding.Metric,
            Value = finding.Value,
            Usual = finding.Usual,
            Ratio = finding.Ratio,
            DetectedAt = now.ToUniversalTime(),
        };
    }
}
