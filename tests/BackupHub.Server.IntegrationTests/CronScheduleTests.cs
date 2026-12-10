using BackupHub.Domain.Jobs;
using BackupHub.Infrastructure.Jobs;

namespace BackupHub.Server.IntegrationTests;

/// <summary>
/// Phase 05, sub-step 05a-1: the schedules worked out with Cronos (no database), including the daylight saving time
/// changes of Europe/Paris in 2026 (29 March, 02:00 -> 03:00; 25 October, 03:00 -> 02:00).
/// </summary>
public sealed class CronScheduleTests
{
    private static readonly CronosSchedule Cron = new();
    private static readonly TimeZoneInfo Paris = TimeZoneInfo.FindSystemTimeZoneById("Europe/Paris");

    private static JobSchedule Schedule(string cron, string timeZone = "Europe/Paris")
    {
        JobSchedule.TryCreate(new JobScheduleInput(cron, timeZone, null), Cron, out var schedule, out var errors).Should().BeTrue(string.Join(", ", errors.SelectMany(e => e.Value)));
        return schedule!;
    }

    private static DateTimeOffset Utc(int month, int day, int hour, int minute) => new(2026, month, day, hour, minute, 0, TimeSpan.Zero);

    [Fact]
    public void EveryFiveMinutes_StaysFiveMinutesApart_AcrossBothChanges()
    {
        var schedule = Schedule("*/5 * * * *");

        foreach (var day in new[] { Utc(3, 28, 22, 0), Utc(10, 24, 22, 0) })
        {
            var runs = schedule.NextOccurrences(Cron, day, 24 * 12 + 12);
            runs.Zip(runs.Skip(1), (a, b) => b - a).Should().AllSatisfy(gap => gap.Should().Be(TimeSpan.FromMinutes(5)));
            runs.Select(r => TimeZoneInfo.ConvertTime(r, Paris).Minute % 5).Should().AllSatisfy(minute => minute.Should().Be(0), "local times stay on the 5-minute marks");
        }
    }

    [Fact]
    public void AShortLocalDay_HasFewerRuns_AndALongOneMore()
    {
        var schedule = Schedule("*/5 * * * *");

        // 29 March is 23 hours long in Paris, 25 October 25 hours.
        CountLocalDay(schedule, Utc(3, 28, 23, 0), Utc(3, 29, 22, 0)).Should().Be(23 * 12);
        CountLocalDay(schedule, Utc(10, 24, 22, 0), Utc(10, 25, 23, 0)).Should().Be(25 * 12);
    }

    [Fact]
    public void ATimeSkippedInSpring_RunsOnceAtTheChange()
    {
        var runs = Schedule("30 2 * * *").NextOccurrences(Cron, Utc(3, 28, 12, 0), 2);

        // 02:30 does not exist on 29 March: the run happens at 03:00 summer time, once.
        runs[0].Should().Be(Utc(3, 29, 1, 0));
        runs[1].Should().Be(Utc(3, 30, 0, 30));
    }

    [Fact]
    public void ATimeRepeatedInAutumn_RunsOnce()
    {
        var runs = Schedule("30 2 * * *").NextOccurrences(Cron, Utc(10, 24, 12, 0), 2);

        // 02:30 happens twice on 25 October: the job runs at the first one only.
        runs[0].Should().Be(Utc(10, 25, 0, 30));
        runs[1].Should().Be(Utc(10, 26, 1, 30));
    }

    [Fact]
    public void ADailyRun_KeepsItsLocalHour_WhenTheOffsetChanges()
    {
        var runs = Schedule("0 9 * * *").NextOccurrences(Cron, Utc(3, 27, 12, 0), 3);

        runs.Select(r => TimeZoneInfo.ConvertTime(r, Paris).Hour).Should().AllSatisfy(hour => hour.Should().Be(9));
        runs.Select(r => r.UtcDateTime.Hour).Should().Equal(8, 7, 7);
    }

    [Fact]
    public void TheTimeZone_IsTheJobs()
    {
        Schedule("0 9 * * *", "UTC").NextOccurrences(Cron, Utc(6, 1, 0, 0), 1).Single().Should().Be(Utc(6, 1, 9, 0));
        Schedule("0 9 * * *", "Asia/Tokyo").NextOccurrences(Cron, Utc(6, 1, 0, 0), 1).Single().Should().Be(Utc(6, 2, 0, 0));
    }

    [Theory]
    [InlineData("*/5 * * * *", true)]
    [InlineData("*/4 * * * *", false)]
    [InlineData("0,4 3 * * *", false)]
    [InlineData("0,5 3 * * *", true)]
    [InlineData("59 23 * * *", true)]
    [InlineData("2,59 0,23 * * *", false)]
    [InlineData("0 0 29 2 *", true)]
    [InlineData("0 0 30 2 *", false)]
    [InlineData("0 2 * * MON-FRI", true)]
    [InlineData("0 2 L * *", true)]
    public void AnExpression_IsAcceptedOnlyWhenItRunsAtMostEveryFiveMinutes(string cron, bool accepted)
    {
        JobSchedule.TryCreate(new JobScheduleInput(cron, "Europe/Paris", null), Cron, out var schedule, out var errors).Should().Be(accepted);

        if (accepted)
        {
            schedule.Should().NotBeNull();
        }
        else
        {
            errors.Should().ContainKey("schedule.cron");
        }
    }

    [Theory]
    [InlineData("0 2 * *")]
    [InlineData("0 0 2 * * *")]
    [InlineData("@daily")]
    [InlineData("60 2 * * *")]
    [InlineData("0 2 * * 8")]
    [InlineData("rm -rf /")]
    public void AMalformedExpression_IsRefused(string cron)
    {
        JobSchedule.TryCreate(new JobScheduleInput(cron, "UTC", null), Cron, out _, out var errors).Should().BeFalse();

        errors.Should().ContainKey("schedule.cron");
    }

    private static int CountLocalDay(JobSchedule schedule, DateTimeOffset start, DateTimeOffset end) =>
        schedule.NextOccurrences(Cron, start.AddTicks(-1), 400).Count(r => r < end);
}
