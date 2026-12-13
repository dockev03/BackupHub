using BackupHub.Domain.Notifications;

namespace BackupHub.Domain.Tests.Notifications;

public sealed class AnomalyDetectorTests
{
    private const long MiB = 1024 * 1024;

    /// <summary>Twenty backups of about 100 MiB in about 4 minutes, as a stable job writes them.</summary>
    private static List<RunSample> Stable() =>
    [
        .. Enumerable.Range(0, 20).Select(i => new RunSample((100 + ((i % 5) * 3) - 6) * MiB, 240_000 + ((i % 4) * 5_000))),
    ];

    [Fact]
    public void AVolumeFifteenTimesTheUsual_IsAnAnomaly_WithItsRatio()
    {
        var findings = AnomalyDetector.Detect(Stable(), new RunSample(1500 * MiB, 250_000));

        var finding = findings.Should().ContainSingle().Subject;
        finding.Metric.Should().Be(AnomalyMetric.DataAdded);
        finding.Value.Should().Be(1500 * MiB);
        finding.Usual.Should().Be(100 * MiB);
        finding.Ratio.Should().Be(15);
    }

    [Fact]
    public void AStableHistory_GivesNoFalsePositive()
    {
        var history = Stable();
        for (var i = 0; i < history.Count; i++)
        {
            // Each run of the history, checked against the others.
            var others = history.Where((_, index) => index != i).ToList();
            AnomalyDetector.Detect(others, history[i]).Should().BeEmpty();
        }

        // 70 % more volume and a slower run stay within the habit (median 100 MiB, deviation floored to 16 MiB: up to 180 MiB).
        AnomalyDetector.Detect(history, new RunSample(170 * MiB, 330_000)).Should().BeEmpty();
    }

    [Fact]
    public void ALongerDuration_IsAnAnomalyToo()
    {
        var findings = AnomalyDetector.Detect(Stable(), new RunSample(100 * MiB, 3_600_000));

        findings.Should().ContainSingle().Which.Metric.Should().Be(AnomalyMetric.Duration);
    }

    [Fact]
    public void Less_IsNeverAnAnomaly()
    {
        AnomalyDetector.Detect(Stable(), new RunSample(0, 1_000)).Should().BeEmpty();
    }

    [Fact]
    public void AJobThatUsuallyAddsNothing_IsNotAlarmedByAFewMegabytes_ButIsByGigabytes()
    {
        var idle = Enumerable.Range(0, 10).Select(_ => new RunSample(0, 30_000)).ToList();

        AnomalyDetector.Detect(idle, new RunSample(50 * MiB, 30_000)).Should().BeEmpty();
        var finding = AnomalyDetector.Detect(idle, new RunSample(2048 * MiB, 30_000)).Should().ContainSingle().Subject;
        finding.Usual.Should().Be(0);
        finding.Ratio.Should().BeNull();
    }

    [Fact]
    public void BelowFiveRuns_ThereIsNoReferenceYet()
    {
        AnomalyDetector.Detect(Stable().Take(4).ToList(), new RunSample(1500 * MiB, 250_000)).Should().BeEmpty();
        AnomalyDetector.Detect(Stable().Take(5).ToList(), new RunSample(1500 * MiB, 250_000)).Should().ContainSingle();
    }

    [Fact]
    public void OnlyTheTwentyNewestRuns_MakeTheReference()
    {
        // Twenty recent runs of 1 GiB, then older ones of 10 MiB: 1 GiB is now the habit.
        var history = Enumerable.Range(0, 20).Select(_ => new RunSample(1024 * MiB, 240_000))
            .Concat(Enumerable.Range(0, 30).Select(_ => new RunSample(10 * MiB, 240_000)))
            .ToList();

        AnomalyDetector.Detect(history, new RunSample(1100 * MiB, 240_000)).Should().BeEmpty();
    }

    [Fact]
    public void TheFactor_SetsHowFar()
    {
        // Usual 100 MiB, deviation 3 MiB floored to 16 MiB: past 132 MiB with a factor of 2, past 180 MiB with 5.
        var history = Stable();

        AnomalyDetector.Detect(history, new RunSample(150 * MiB, 240_000), factor: 2).Should().ContainSingle();
        AnomalyDetector.Detect(history, new RunSample(150 * MiB, 240_000), factor: 5).Should().BeEmpty();
    }

    [Fact]
    public void AnUnknownFigure_IsNotJudged()
    {
        var history = Enumerable.Range(0, 10).Select(_ => new RunSample(null, null)).ToList();

        AnomalyDetector.Detect(history, new RunSample(1500 * MiB, 3_600_000)).Should().BeEmpty();
        AnomalyDetector.Detect(Stable(), new RunSample(null, null)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(21)]
    public void TheFactor_IsBounded(int factor)
    {
        var detect = () => AnomalyDetector.Detect(Stable(), new RunSample(0, 0), factor);

        detect.Should().Throw<ArgumentOutOfRangeException>();
    }
}
