using BackupHub.Agent.Jobs;
using BackupHub.Contracts.V1;

namespace BackupHub.Agent.Tests.Jobs;

public sealed class BandwidthPlanTests
{
    private const int Monday = 1;
    private const int Tuesday = 2;
    private const int Friday = 16;
    private const int Saturday = 32;
    private const int Sunday = 64;
    private const int Weekdays = 31;
    private const int Everyday = 127;

    // Paris is UTC+1 in winter and UTC+2 in summer. 2026-12-07 is a Monday, 2026-12-12 a Saturday.
    private static DateTimeOffset Paris(int month, int day, int hour, int minute = 0)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Paris");
        var local = new DateTime(2026, month, day, hour, minute, 0, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, zone.GetUtcOffset(local));
    }

    private static BandwidthWindow Window(int startHour, int endHour, int days = Everyday, int kib = 2048, int startMinute = 0, int endMinute = 0) => new()
    {
        StartMinute = (startHour * 60) + startMinute,
        EndMinute = (endHour * 60) + endMinute,
        Days = days,
        KibPerSecond = kib,
    };

    private static BandwidthLimit Limit(int defaultKib, params BandwidthWindow[] windows)
    {
        var limit = new BandwidthLimit { DefaultKibPerSecond = defaultKib, TimeZone = "Europe/Paris" };
        limit.Windows.Add(windows);
        return limit;
    }

    private static int? Resolve(BandwidthLimit? limit, DateTimeOffset now) => BandwidthPlan.Resolve(limit, now, out _);

    [Fact]
    public void NoLimit_MeansUnlimited()
    {
        Resolve(null, Paris(12, 7, 10)).Should().BeNull();
    }

    [Fact]
    public void ADefaultLimitAlone_AppliesAtAnyTime()
    {
        Resolve(Limit(512), Paris(12, 7, 3)).Should().Be(512);
        Resolve(Limit(512), Paris(12, 12, 15)).Should().Be(512);
    }

    [Fact]
    public void ZeroMeansUnlimited_ForTheDefaultAndForAWindow()
    {
        Resolve(Limit(0), Paris(12, 7, 10)).Should().BeNull();
        Resolve(Limit(512, Window(8, 19, kib: 0)), Paris(12, 7, 10)).Should().BeNull();
    }

    [Fact]
    public void TheWindowApplies_InsideIt_AndTheDefaultOutside()
    {
        // 2 MiB/s from 08:00 to 19:00, unlimited at night.
        var limit = Limit(0, Window(8, 19, kib: 2048));

        Resolve(limit, Paris(12, 7, 8, 0)).Should().Be(2048);
        Resolve(limit, Paris(12, 7, 18, 59)).Should().Be(2048);
        Resolve(limit, Paris(12, 7, 7, 59)).Should().BeNull();
        Resolve(limit, Paris(12, 7, 19, 0)).Should().BeNull();
    }

    [Fact]
    public void TheDaysMask_RestrictsTheWindow()
    {
        var limit = Limit(0, Window(8, 19, Weekdays));

        Resolve(limit, Paris(12, 7, 10)).Should().Be(2048);   // Monday
        Resolve(limit, Paris(12, 11, 10)).Should().Be(2048);  // Friday
        Resolve(limit, Paris(12, 12, 10)).Should().BeNull();  // Saturday
        Resolve(limit, Paris(12, 13, 10)).Should().BeNull();  // Sunday
    }

    [Fact]
    public void AWindowCrossingMidnight_BelongsToTheDayItStarts()
    {
        // Friday evening to Saturday morning only.
        var limit = Limit(0, Window(22, 6, Friday, kib: 100));

        Resolve(limit, Paris(12, 11, 23)).Should().Be(100);   // Friday 23:00
        Resolve(limit, Paris(12, 12, 5, 59)).Should().Be(100); // Saturday 05:59
        Resolve(limit, Paris(12, 12, 6, 0)).Should().BeNull(); // Saturday 06:00
        Resolve(limit, Paris(12, 12, 23)).Should().BeNull();   // Saturday evening: not a Friday start
        Resolve(limit, Paris(12, 11, 5)).Should().BeNull();    // Friday morning: Thursday did not start it
    }

    [Fact]
    public void AWindowCrossingMidnight_FromSunday_ReachesMonday()
    {
        var limit = Limit(0, Window(22, 6, Sunday, kib: 100));

        Resolve(limit, Paris(12, 14, 3)).Should().Be(100);  // Monday 03:00
        Resolve(limit, Paris(12, 13, 3)).Should().BeNull(); // Sunday 03:00: Saturday did not start it
    }

    [Fact]
    public void TheFirstWindowThatHoldsTheMomentWins()
    {
        var limit = Limit(0, Window(8, 12, kib: 100), Window(10, 14, kib: 200));

        Resolve(limit, Paris(12, 7, 11)).Should().Be(100);
        Resolve(limit, Paris(12, 7, 13)).Should().Be(200);
    }

    [Fact]
    public void TheWindowsAreReadInTheJobsTimeZone_NotInTheMachinesNorUtc()
    {
        var limit = Limit(0, Window(8, 19));

        // 07:30 UTC is 08:30 in Paris (winter): inside. 17:30 UTC is 18:30 in Paris: still inside; 18:30 UTC is 19:30: outside.
        Resolve(limit, new DateTimeOffset(2026, 12, 7, 7, 30, 0, TimeSpan.Zero)).Should().Be(2048);
        Resolve(limit, new DateTimeOffset(2026, 12, 7, 17, 30, 0, TimeSpan.Zero)).Should().Be(2048);
        Resolve(limit, new DateTimeOffset(2026, 12, 7, 18, 30, 0, TimeSpan.Zero)).Should().BeNull();
    }

    [Fact]
    public void ADifferentZone_ShiftsTheWindow()
    {
        var limit = Limit(0, Window(8, 19));
        limit.TimeZone = "Asia/Tokyo";

        // 00:30 UTC is 09:30 in Tokyo.
        Resolve(limit, new DateTimeOffset(2026, 12, 7, 0, 30, 0, TimeSpan.Zero)).Should().Be(2048);
        Resolve(limit, new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero)).Should().BeNull();
    }

    [Fact]
    public void TheDaylightSavingShift_IsFollowed()
    {
        var limit = Limit(0, Window(8, 19));

        // In July Paris is UTC+2: 06:30 UTC is 08:30 local (inside), 05:30 UTC is 07:30 (outside).
        Resolve(limit, new DateTimeOffset(2026, 7, 6, 6, 30, 0, TimeSpan.Zero)).Should().Be(2048);
        Resolve(limit, new DateTimeOffset(2026, 7, 6, 5, 30, 0, TimeSpan.Zero)).Should().BeNull();
    }

    [Fact]
    public void AnUnknownTimeZone_IgnoresTheWindows_AndKeepsTheDefault()
    {
        var limit = Limit(300, Window(0, 23, kib: 1));
        limit.TimeZone = "Mars/Olympus";

        BandwidthPlan.Resolve(limit, Paris(12, 7, 10), out var unknown).Should().Be(300);

        unknown.Should().BeTrue();
    }

    [Theory]
    [InlineData(-1, 600)]
    [InlineData(1440, 600)]
    [InlineData(600, -1)]
    [InlineData(600, 1440)]
    [InlineData(600, 600)]
    public void AMeaninglessWindow_IsSkipped(int start, int end)
    {
        var limit = Limit(300, new BandwidthWindow { StartMinute = start, EndMinute = end, Days = Everyday, KibPerSecond = 1 });

        Resolve(limit, Paris(12, 7, 10)).Should().Be(300);
    }

    [Fact]
    public void ADayMaskWithoutDays_NeverHolds()
    {
        Resolve(Limit(300, Window(0, 23, days: 0, kib: 1)), Paris(12, 7, 10)).Should().Be(300);
    }

    [Fact]
    public void AHugeLimit_IsClamped_AndANegativeOneIsUnlimited()
    {
        Resolve(Limit(int.MaxValue), Paris(12, 7, 10)).Should().Be(BandwidthPlan.MaxKiBPerSecond);
        Resolve(Limit(-5), Paris(12, 7, 10)).Should().BeNull();
    }

    [Fact]
    public void TheResultIsWorkedOutFromTheMomentGiven_NotFromTheClockOfTheCall()
    {
        var limit = Limit(0, Window(8, 19, Tuesday));

        Resolve(limit, Paris(12, 8, 10)).Should().Be(2048);
        Resolve(limit, Paris(12, 7, 10)).Should().BeNull();
    }
}
