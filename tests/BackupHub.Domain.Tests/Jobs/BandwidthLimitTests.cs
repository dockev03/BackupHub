using BackupHub.Domain.Jobs;

namespace BackupHub.Domain.Tests.Jobs;

public sealed class BandwidthLimitTests
{
    private static BandwidthWindowInput Window(string start = "08:00", string end = "19:00", string[]? days = null, int? kib = 2048) =>
        new(start, end, days, kib);

    private static BandwidthLimitInput Input(int? defaultLimit = null, string? timeZone = null, params BandwidthWindowInput?[] windows) =>
        new(defaultLimit, timeZone, windows);

    [Fact]
    public void TryCreate_NoInput_MeansUnlimited()
    {
        BandwidthLimit.TryCreate(null, out var limit, out var errors).Should().BeTrue();

        limit.Should().BeNull();
        errors.Should().BeEmpty();
    }

    [Fact]
    public void TryCreate_NoDefaultAndNoWindow_MeansUnlimited()
    {
        BandwidthLimit.TryCreate(Input(), out var limit, out _).Should().BeTrue();

        limit.Should().BeNull();
    }

    [Fact]
    public void TryCreate_DefaultAndWindows_AreKept_WithParisAsTheDefaultTimeZone()
    {
        BandwidthLimit.TryCreate(Input(null, null, Window()), out var limit, out var errors).Should().BeTrue(string.Join(", ", errors.Keys));

        limit!.DefaultKiBPerSecond.Should().BeNull();
        limit.TimeZone.Should().Be("Europe/Paris");
        limit.Windows.Should().ContainSingle();
        limit.Windows[0].Start.Should().Be(new TimeOnly(8, 0));
        limit.Windows[0].End.Should().Be(new TimeOnly(19, 0));
        limit.Windows[0].Days.Should().Be(BandwidthDays.Everyday);
        limit.Windows[0].KiBPerSecond.Should().Be(2048);
    }

    [Fact]
    public void TryCreate_UnlimitedWindow_HasNoLimit()
    {
        BandwidthLimit.TryCreate(Input(512, "Europe/Paris", Window("22:00", "06:00", kib: null)), out var limit, out _).Should().BeTrue();

        limit!.DefaultKiBPerSecond.Should().Be(512);
        limit.Windows[0].KiBPerSecond.Should().BeNull();
    }

    [Theory]
    [InlineData(new[] { "weekdays" }, BandwidthDays.Weekdays)]
    [InlineData(new[] { "weekend" }, BandwidthDays.Weekend)]
    [InlineData(new[] { "everyday" }, BandwidthDays.Everyday)]
    [InlineData(new[] { "MON", " wed " }, BandwidthDays.Monday | BandwidthDays.Wednesday)]
    [InlineData(new[] { "sat", "weekend" }, BandwidthDays.Weekend)]
    public void TryCreate_Days_AcceptNamesAndPresets(string[] names, BandwidthDays expected)
    {
        BandwidthLimit.TryCreate(Input(null, null, Window(days: names)), out var limit, out _).Should().BeTrue();

        limit!.Windows[0].Days.Should().Be(expected);
    }

    [Fact]
    public void TryCreate_EmptyDays_MeansEveryDay()
    {
        BandwidthLimit.TryCreate(Input(null, null, Window(days: [])), out var limit, out _).Should().BeTrue();

        limit!.Windows[0].Days.Should().Be(BandwidthDays.Everyday);
    }

    [Fact]
    public void DayNames_ListsTheDaysInWeekOrder()
    {
        BandwidthLimit.DayNames(BandwidthDays.Sunday | BandwidthDays.Monday | BandwidthDays.Thursday).Should().Equal("mon", "thu", "sun");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(BandwidthLimit.MaxKiBPerSecond + 1)]
    public void TryCreate_DefaultLimitOutOfRange_IsRefused(int value)
    {
        BandwidthLimit.TryCreate(Input(value), out _, out var errors).Should().BeFalse();

        errors.Should().ContainKey("bandwidth");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(BandwidthLimit.MaxKiBPerSecond + 1)]
    public void TryCreate_WindowLimitOutOfRange_IsRefused(int value)
    {
        BandwidthLimit.TryCreate(Input(null, null, Window(kib: value)), out _, out var errors).Should().BeFalse();

        errors.Should().ContainKey("bandwidth.windows[0]");
    }

    [Fact]
    public void TryCreate_BoundsAreAccepted()
    {
        BandwidthLimit.TryCreate(Input(BandwidthLimit.MinKiBPerSecond, null, Window(kib: BandwidthLimit.MaxKiBPerSecond)), out _, out _).Should().BeTrue();
    }

    [Theory]
    [InlineData("8:00", "19:00")]
    [InlineData("24:00", "19:00")]
    [InlineData("08:00", "19:60")]
    [InlineData("08h00", "19:00")]
    [InlineData("", "19:00")]
    [InlineData(null, "19:00")]
    [InlineData("08:00", null)]
    public void TryCreate_MalformedTimes_AreRefused(string? start, string? end)
    {
        BandwidthLimit.TryCreate(Input(null, null, Window(start!, end!)), out _, out var errors).Should().BeFalse();

        errors.Should().ContainKey("bandwidth.windows[0]");
    }

    [Fact]
    public void TryCreate_SameStartAndEnd_IsRefused()
    {
        BandwidthLimit.TryCreate(Input(null, null, Window("08:00", "08:00")), out _, out var errors).Should().BeFalse();

        errors.Should().ContainKey("bandwidth.windows[0]");
    }

    [Fact]
    public void TryCreate_UnknownDay_IsRefused()
    {
        BandwidthLimit.TryCreate(Input(null, null, Window(days: ["mon", "funday"])), out _, out var errors).Should().BeFalse();

        errors.Should().ContainKey("bandwidth.windows[0]");
    }

    [Fact]
    public void TryCreate_UnknownTimeZone_IsRefused()
    {
        BandwidthLimit.TryCreate(Input(null, "Mars/Olympus"), out _, out var errors).Should().BeFalse();

        errors.Should().ContainKey("bandwidth");
    }

    [Fact]
    public void TryCreate_TooManyWindows_IsRefused()
    {
        var windows = Enumerable.Range(0, BandwidthLimit.MaxWindows + 1)
            .Select(i => Window($"{i % 24:00}:00", $"{(i + 1) % 24:00}:00", days: [Days[i % 7]]))
            .ToArray();

        BandwidthLimit.TryCreate(Input(null, null, windows), out _, out var errors).Should().BeFalse();

        errors.Should().ContainKey("bandwidth");
    }

    private static readonly string[] Days = ["mon", "tue", "wed", "thu", "fri", "sat", "sun"];

    [Fact]
    public void TryCreate_NullWindow_IsRefused()
    {
        BandwidthLimit.TryCreate(Input(null, null, [null]), out _, out var errors).Should().BeFalse();

        errors.Should().ContainKey("bandwidth.windows[0]");
    }

    [Fact]
    public void TryCreate_OverlappingWindows_AreRefused()
    {
        BandwidthLimit.TryCreate(Input(null, null, Window("08:00", "12:00"), Window("11:59", "14:00")), out _, out var errors).Should().BeFalse();

        errors.Should().ContainKey("bandwidth");
    }

    [Fact]
    public void TryCreate_AdjacentWindows_AreAccepted()
    {
        BandwidthLimit.TryCreate(Input(null, null, Window("08:00", "12:00"), Window("12:00", "14:00")), out _, out _).Should().BeTrue();
    }

    [Fact]
    public void TryCreate_WindowsOnDifferentDays_DoNotOverlap()
    {
        BandwidthLimit.TryCreate(
            Input(null, null, Window("08:00", "19:00", ["weekdays"]), Window("08:00", "19:00", ["weekend"])),
            out _,
            out _).Should().BeTrue();
    }

    [Fact]
    public void TryCreate_WindowCrossingMidnight_OverlapsTheStartOfTheNextDay()
    {
        // Friday 22:00 to 06:00 covers Saturday 00:00 to 06:00.
        BandwidthLimit.TryCreate(
            Input(null, null, Window("22:00", "06:00", ["fri"]), Window("05:00", "07:00", ["sat"])),
            out _,
            out var errors).Should().BeFalse();

        errors.Should().ContainKey("bandwidth");
    }

    [Fact]
    public void TryCreate_WindowCrossingMidnight_FromSundayWrapsToMonday()
    {
        BandwidthLimit.TryCreate(
            Input(null, null, Window("22:00", "06:00", ["sun"]), Window("05:00", "07:00", ["mon"])),
            out _,
            out var errors).Should().BeFalse();

        errors.Should().ContainKey("bandwidth");
    }

    [Fact]
    public void TryCreate_WindowCrossingMidnight_DoesNotOverlapTheEveningOfTheNextDay()
    {
        BandwidthLimit.TryCreate(
            Input(null, null, Window("22:00", "06:00", ["fri"]), Window("08:00", "19:00", ["sat"])),
            out _,
            out _).Should().BeTrue();
    }

    [Fact]
    public void TryCreate_ReportsEveryProblem_WithoutStoppingAtTheFirst()
    {
        BandwidthLimit.TryCreate(Input(0, "Mars/Olympus", Window("x", "19:00"), Window("08:00", "08:00")), out _, out var errors).Should().BeFalse();

        errors.Keys.Should().BeEquivalentTo("bandwidth", "bandwidth.windows[0]", "bandwidth.windows[1]");
    }
}
