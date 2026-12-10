using BackupHub.Domain.Jobs;

namespace BackupHub.Domain.Tests.Jobs;

public sealed class JobRunTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);
    private static readonly Guid JobId = Guid.NewGuid();
    private static readonly Guid AgentId = Guid.NewGuid();

    private static RunSummary Summary(long durationMs = 60_000) =>
        RunSummary.TryCreate(new string('a', 64), 3, 2, 10, 4096, 1_000_000, durationMs)!;

    private static JobRun Running() => JobRun.Start(Guid.NewGuid(), JobId, AgentId, RunTrigger.Manual, Now, Now);

    [Fact]
    public void Start_IsRunning_SeenNow()
    {
        var run = JobRun.Start(Guid.NewGuid(), JobId, AgentId, RunTrigger.Manual, Now.AddSeconds(-2), Now);

        run.Status.Should().Be(RunStatus.Running);
        run.StartedAt.Should().Be(Now.AddSeconds(-2));
        run.FinishedAt.Should().BeNull();
        run.LastSeenAt.Should().Be(Now);
        run.Matches(JobId, AgentId).Should().BeTrue();
        run.Matches(JobId, Guid.NewGuid()).Should().BeFalse();
        run.Matches(Guid.NewGuid(), AgentId).Should().BeFalse();
    }

    [Fact]
    public void Finish_Succeeded_KeepsTheSummary()
    {
        var run = Running();

        run.Finish(RunStatus.Succeeded, Now.AddMinutes(1), Summary(), null, Now.AddMinutes(1)).Should().BeTrue();

        run.Status.Should().Be(RunStatus.Succeeded);
        run.FinishedAt.Should().Be(Now.AddMinutes(1));
        run.SnapshotId.Should().Be(new string('a', 64));
        run.FilesNew.Should().Be(3);
        run.FilesChanged.Should().Be(2);
        run.FilesUnmodified.Should().Be(10);
        run.DataAddedBytes.Should().Be(4096);
        run.TotalBytesProcessed.Should().Be(1_000_000);
        run.DurationMs.Should().Be(60_000);
        run.ErrorMessage.Should().BeNull();
    }

    [Fact]
    public void Finish_Twice_KeepsTheFirstEnd()
    {
        var run = Running();
        run.Finish(RunStatus.Failed, Now.AddSeconds(30), null, "Source missing.", Now.AddSeconds(30));

        run.Finish(RunStatus.Succeeded, Now.AddMinutes(1), Summary(), null, Now.AddMinutes(1)).Should().BeFalse();
        run.Finish(RunStatus.Failed, Now.AddMinutes(1), null, "Other.", Now.AddMinutes(1)).Should().BeFalse();

        run.Status.Should().Be(RunStatus.Failed);
        run.ErrorMessage.Should().Be("Source missing.");
        run.FinishedAt.Should().Be(Now.AddSeconds(30));
        run.DurationMs.Should().Be(30_000);
        run.SnapshotId.Should().BeNull();
    }

    [Fact]
    public void Finish_RequiresAFinalStatus()
    {
        var run = Running();

        var act = () => run.Finish(RunStatus.Lost, Now, null, null, Now);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void Finish_BoundsTheMessage_AndNeverEndsBeforeTheStart()
    {
        var run = Running();

        run.Finish(RunStatus.Failed, Now.AddHours(-1), null, " x\0" + new string('y', 2000), Now);

        run.ErrorMessage.Should().HaveLength(JobRun.MessageMaxLength).And.StartWith("xy");
        run.FinishedAt.Should().Be(run.StartedAt);
        run.DurationMs.Should().Be(0);
    }

    [Fact]
    public void Finish_SucceededWithWarning_KeepsTheWarning()
    {
        var run = Running();

        run.Finish(RunStatus.Succeeded, Now.AddMinutes(1), Summary(), "2 files could not be read.", Now);

        run.Status.Should().Be(RunStatus.Succeeded);
        run.ErrorMessage.Should().Be("2 files could not be read.");
    }

    [Fact]
    public void Ended_WithoutAStart_DatesTheStartFromTheDuration()
    {
        var run = JobRun.Ended(Guid.NewGuid(), JobId, AgentId, RunTrigger.Manual, RunStatus.Succeeded, Now, Summary(90_000), null, Now);

        run.Status.Should().Be(RunStatus.Succeeded);
        run.StartedAt.Should().Be(Now.AddSeconds(-90));
        run.FinishedAt.Should().Be(Now);
    }

    [Fact]
    public void Ended_WithoutSummary_StartsAndEndsTogether()
    {
        var run = JobRun.Ended(Guid.NewGuid(), JobId, AgentId, RunTrigger.Scheduled, RunStatus.Cancelled, Now, null, null, Now);

        run.Status.Should().Be(RunStatus.Cancelled);
        run.Trigger.Should().Be(RunTrigger.Scheduled);
        run.StartedAt.Should().Be(Now);
        run.FinishedAt.Should().Be(Now);
    }

    [Fact]
    public void MarkLostIfSilent_OnlyARunningRunSilentSinceTheCutoff()
    {
        var run = Running();

        run.MarkLostIfSilent(Now, Now.AddMinutes(10)).Should().BeFalse("seen exactly at the cutoff");
        run.MarkLostIfSilent(Now.AddSeconds(1), Now.AddMinutes(10)).Should().BeTrue();

        run.Status.Should().Be(RunStatus.Lost);
        run.FinishedAt.Should().Be(Now.AddMinutes(10));

        var ended = Running();
        ended.Finish(RunStatus.Succeeded, Now, Summary(), null, Now);
        ended.MarkLostIfSilent(Now.AddHours(1), Now.AddHours(1)).Should().BeFalse();
        ended.Status.Should().Be(RunStatus.Succeeded);
    }

    [Fact]
    public void Lost_IsRevivedBySeen_AndEndedByLateNews()
    {
        var run = Running();
        run.MarkLostIfSilent(Now.AddMinutes(11), Now.AddMinutes(11));

        run.Seen(Now.AddMinutes(12)).Should().BeTrue();
        run.Status.Should().Be(RunStatus.Running);
        run.FinishedAt.Should().BeNull();
        run.LastSeenAt.Should().Be(Now.AddMinutes(12));

        run.MarkLostIfSilent(Now.AddMinutes(30), Now.AddMinutes(30));
        run.Finish(RunStatus.Succeeded, Now.AddMinutes(31), Summary(), null, Now.AddMinutes(31)).Should().BeTrue();
        run.Status.Should().Be(RunStatus.Succeeded);
    }

    [Fact]
    public void Seen_DoesNotChangeAnEndedRun()
    {
        var run = Running();
        run.Finish(RunStatus.Cancelled, Now, null, null, Now);

        run.Seen(Now.AddMinutes(1)).Should().BeFalse();

        run.Status.Should().Be(RunStatus.Cancelled);
        run.LastSeenAt.Should().Be(Now);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-5L)]
    public void EventTime_Unset_IsTheServerTime(long unixMs) =>
        JobRun.EventTime(unixMs, Now).Should().Be(Now);

    [Fact]
    public void EventTime_KeepsTheAgentClock_UnlessTooFarAhead()
    {
        JobRun.EventTime(Now.AddMinutes(-3).ToUnixTimeMilliseconds(), Now).Should().Be(Now.AddMinutes(-3));
        JobRun.EventTime(Now.AddMinutes(4).ToUnixTimeMilliseconds(), Now).Should().Be(Now.AddMinutes(4));
        JobRun.EventTime(Now.AddMinutes(6).ToUnixTimeMilliseconds(), Now).Should().Be(Now);
    }

    [Theory]
    [InlineData("", 0L)]
    [InlineData("ABCDEF", 0L)]
    [InlineData("abc-def", 0L)]
    [InlineData("abcdef", -1L)]
    public void RunSummary_RefusesAFaultySummary(string snapshotId, long filesNew) =>
        RunSummary.TryCreate(snapshotId, filesNew, 0, 0, 0, 0, 0).Should().BeNull();

    [Fact]
    public void RunSummary_RefusesALongSnapshotIdAndNegativeCounts()
    {
        RunSummary.TryCreate(new string('a', 65), 0, 0, 0, 0, 0, 0).Should().BeNull();
        RunSummary.TryCreate("abcdef", 0, 0, 0, -1, 0, 0).Should().BeNull();
        RunSummary.TryCreate("abcdef", 0, 0, 0, 0, 0, -1).Should().BeNull();
        RunSummary.TryCreate("abcdef", 1, 2, 3, 4, 5, 6).Should().NotBeNull();
    }
}
