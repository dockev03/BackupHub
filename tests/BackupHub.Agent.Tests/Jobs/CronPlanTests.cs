using BackupHub.Agent.Jobs;
using BackupHub.Contracts.V1;

namespace BackupHub.Agent.Tests.Jobs;

/// <summary>Phase 05, sub-step 05a-2: the agent reads the job's cron on its own clock, in the job's time zone.</summary>
public sealed class CronPlanTests
{
    private static CronPlan Plan(string cron, string timeZone = "Europe/Paris")
    {
        var plan = CronPlan.TryCreate(new JobDefinition { JobId = Guid.NewGuid().ToString(), Cron = cron, Timezone = timeZone }, out var error);
        plan.Should().NotBeNull(error);
        return plan!;
    }

    [Fact]
    public void EveryFiveMinutes_RunsOnTheNextMultipleOfFive()
    {
        var plan = Plan("*/5 * * * *");

        plan.NextAfter(new DateTimeOffset(2026, 12, 10, 10, 2, 30, TimeSpan.Zero)).Should().Be(new DateTimeOffset(2026, 12, 10, 10, 5, 0, TimeSpan.Zero));
        plan.NextAfter(new DateTimeOffset(2026, 12, 10, 10, 5, 0, TimeSpan.Zero)).Should().Be(new DateTimeOffset(2026, 12, 10, 10, 10, 0, TimeSpan.Zero), "strictly after");
    }

    [Fact]
    public void ADailyTime_IsReadInTheJobTimeZone()
    {
        var plan = Plan("30 2 * * *");

        // Winter in Paris: UTC+1.
        plan.NextAfter(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero)).Should().Be(new DateTimeOffset(2026, 12, 11, 1, 30, 0, TimeSpan.Zero));
    }

    [Fact]
    public void ASkippedHourInSpring_RunsOnceAtTheChange()
    {
        var plan = Plan("30 2 * * *");

        // 29 March 2026 in Paris: 02:00 -> 03:00 (01:00 UTC). 02:30 does not exist: the run happens at 03:00 local.
        var next = plan.NextAfter(new DateTimeOffset(2026, 3, 28, 12, 0, 0, TimeSpan.Zero));

        next.Should().Be(new DateTimeOffset(2026, 3, 29, 1, 0, 0, TimeSpan.Zero));
        plan.NextAfter(next!.Value).Should().Be(new DateTimeOffset(2026, 3, 30, 0, 30, 0, TimeSpan.Zero), "summer time: UTC+2");
    }

    [Fact]
    public void ARepeatedHourInAutumn_RunsOnce()
    {
        var plan = Plan("30 2 * * *");

        // 25 October 2026 in Paris: 03:00 -> 02:00 (01:00 UTC). 02:30 happens twice, the job runs once.
        var first = plan.NextAfter(new DateTimeOffset(2026, 10, 24, 12, 0, 0, TimeSpan.Zero));

        first.Should().Be(new DateTimeOffset(2026, 10, 25, 0, 30, 0, TimeSpan.Zero));
        plan.NextAfter(first!.Value).Should().Be(new DateTimeOffset(2026, 10, 26, 1, 30, 0, TimeSpan.Zero));
    }

    [Fact]
    public void AnInterval_KeepsItsRealTimeInterval_AcrossTheAutumnChange()
    {
        var plan = Plan("*/5 * * * *");
        var at = new DateTimeOffset(2026, 10, 25, 0, 50, 0, TimeSpan.Zero);

        for (var i = 0; i < 24; i++)
        {
            var next = plan.NextAfter(at)!.Value;
            (next - at).Should().Be(TimeSpan.FromMinutes(5));
            at = next;
        }
    }

    [Fact]
    public void MissedBetween_SaysWhetherAnOccurrenceFellInTheInterval()
    {
        var plan = Plan("0 3 * * *", "UTC");
        var lastSuccess = new DateTimeOffset(2026, 12, 9, 3, 0, 5, TimeSpan.Zero);

        plan.MissedBetween(lastSuccess, new DateTimeOffset(2026, 12, 10, 2, 59, 0, TimeSpan.Zero)).Should().BeFalse();
        plan.MissedBetween(lastSuccess, new DateTimeOffset(2026, 12, 10, 3, 0, 0, TimeSpan.Zero)).Should().BeTrue();
        plan.MissedBetween(lastSuccess, new DateTimeOffset(2026, 12, 12, 9, 0, 0, TimeSpan.Zero)).Should().BeTrue("several missed occurrences");
    }

    [Fact]
    public void AJobWithoutCron_HasNoPlan_AndNoError()
    {
        CronPlan.TryCreate(new JobDefinition(), out var error).Should().BeNull();

        error.Should().BeEmpty();
    }

    [Theory]
    [InlineData("@daily", "Europe/Paris")]
    [InlineData("0 0 3 * * *", "Europe/Paris")]
    [InlineData("61 * * * *", "Europe/Paris")]
    [InlineData("0 3 * * *", "Mars/Olympus_Mons")]
    [InlineData("0 3 * * *", "")]
    public void AnUnreadableCronOrTimeZone_HasNoPlan_AndSaysWhy(string cron, string timeZone)
    {
        CronPlan.TryCreate(new JobDefinition { Cron = cron, Timezone = timeZone }, out var error).Should().BeNull();

        error.Should().NotBeEmpty();
    }
}
