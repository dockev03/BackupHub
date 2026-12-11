using BackupHub.Domain.Jobs;

namespace BackupHub.Domain.Tests.Jobs;

/// <summary>
/// The rules of <see cref="JobSchedule"/> around the parser, with a stand-in parser that runs every N minutes. The real
/// expressions and the daylight saving time changes are tested with Cronos (<c>CronScheduleTests</c>, server tests).
/// </summary>
public sealed class JobScheduleTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void NoInput_OrNoExpression_MeansOnDemand()
    {
        foreach (var input in new[] { null, new JobScheduleInput(null, "UTC", true), new JobScheduleInput("   ", null, null) })
        {
            JobSchedule.TryCreate(input, new EveryMinutes(60), out var schedule, out var errors).Should().BeTrue();
            schedule.Should().BeNull();
            errors.Should().BeEmpty();
        }
    }

    [Fact]
    public void TheExpression_IsNormalized_TheTimeZoneDefaults_AndCatchingUpIsOnByDefault()
    {
        JobSchedule.TryCreate(new JobScheduleInput("  0\t2  * * * ", null, null), new EveryMinutes(60), out var schedule, out _).Should().BeTrue();

        schedule!.Cron.Should().Be("0 2 * * *");
        schedule.TimeZone.Should().Be(JobSchedule.DefaultTimeZone);
        schedule.CatchUp.Should().BeTrue();
    }

    [Fact]
    public void CatchingUp_CanBeTurnedOff()
    {
        JobSchedule.TryCreate(new JobScheduleInput("0 2 * * *", "UTC", false), new EveryMinutes(60), out var schedule, out _).Should().BeTrue();

        schedule!.CatchUp.Should().BeFalse();
    }

    [Fact]
    public void AnUnknownTimeZone_AndAParserRefusal_AreBothReported()
    {
        JobSchedule.TryCreate(new JobScheduleInput("nope", "Mars/Olympus", null), new EveryMinutes(60, refuse: true), out var schedule, out var errors).Should().BeFalse();

        schedule.Should().BeNull();
        errors.Should().ContainKeys("schedule.cron", "schedule.timeZone");
        errors["schedule.cron"].Should().Equal("refused");
    }

    [Fact]
    public void TooLong_OrWithControlCharacters_IsRefusedBeforeTheParser()
    {
        var parser = new EveryMinutes(60);
        JobSchedule.TryCreate(new JobScheduleInput(new string('1', 129), "UTC", null), parser, out _, out var tooLong).Should().BeFalse();
        JobSchedule.TryCreate(new JobScheduleInput("0 2 * * *\0", "UTC", null), parser, out _, out var control).Should().BeFalse();

        tooLong.Should().ContainKey("schedule.cron");
        control.Should().ContainKey("schedule.cron");
        parser.Validated.Should().Be(0);
    }

    [Theory]
    [InlineData(4, false)]
    [InlineData(5, true)]
    [InlineData(60, true)]
    public void TwoRuns_AreAtLeastFiveMinutesApart(int minutes, bool accepted)
    {
        JobSchedule.TryCreate(new JobScheduleInput("x x x x x", "UTC", null), new EveryMinutes(minutes), out _, out var errors).Should().Be(accepted);

        if (!accepted)
        {
            errors["schedule.cron"].Single().Should().Contain("5 minutes");
        }
    }

    [Fact]
    public void AnExpressionThatNeverRuns_IsRefused()
    {
        JobSchedule.TryCreate(new JobScheduleInput("x x x x x", "UTC", null), new EveryMinutes(60, never: true), out _, out var errors).Should().BeFalse();

        errors["schedule.cron"].Single().Should().Contain("never");
    }

    [Fact]
    public void NextOccurrences_FollowTheParser()
    {
        var parser = new EveryMinutes(30);
        JobSchedule.TryCreate(new JobScheduleInput("x x x x x", "UTC", null), parser, out var schedule, out _).Should().BeTrue();

        schedule!.NextOccurrences(parser, Now, 3).Should().Equal(Now.AddMinutes(30), Now.AddMinutes(60), Now.AddMinutes(90));
        schedule.NextOccurrences(parser, Now, 0).Should().BeEmpty();
    }

    [Fact]
    public void AJob_KeepsItsSchedule_AndLosesIt_WhenTheUpdateHasNone()
    {
        JobSettings.TryCreate("Documents", true, TestSources.Paths("/srv/docs"), [], false, out var settings, out _).Should().BeTrue();
        JobSchedule.TryCreate(new JobScheduleInput("0 2 * * *", "UTC", false), new EveryMinutes(60), out var schedule, out _).Should().BeTrue();

        var job = BackupJob.Create(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), settings! with { Schedule = schedule }, Now);
        job.Schedule.Should().Be(schedule);
        job.Cron.Should().Be("0 2 * * *");
        job.CatchUp.Should().BeFalse();

        job.Update(settings, Now.AddMinutes(1));
        job.Schedule.Should().BeNull();
        job.TimeZone.Should().Be(JobSchedule.DefaultTimeZone);
        job.Revision.Should().Be(2);
    }

    /// <summary>Runs every N minutes from midnight UTC; can refuse every expression or never run.</summary>
    private sealed class EveryMinutes(int minutes, bool refuse = false, bool never = false) : ICronSchedule
    {
        public int Validated { get; private set; }

        public bool TryValidate(string expression, out string reason)
        {
            Validated++;
            reason = refuse ? "refused" : string.Empty;
            return !refuse;
        }

        public DateTimeOffset? NextAfter(string expression, DateTimeOffset after, TimeZoneInfo zone)
        {
            if (never)
            {
                return null;
            }

            var step = TimeSpan.FromMinutes(minutes);
            var since = after - after.UtcDateTime.Date;
            return new DateTimeOffset(after.UtcDateTime.Date, TimeSpan.Zero) + (step * (Math.Floor(since / step) + 1));
        }
    }
}
