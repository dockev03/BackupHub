using BackupHub.Domain.Notifications;

namespace BackupHub.Domain.Tests.Notifications;

public sealed class NotificationSettingsTests
{
    private static readonly Guid Tenant = Guid.NewGuid();

    [Fact]
    public void TheDefaults_AreMondayAtEight_InParis_AndAFactorOfFive()
    {
        NotificationSettings.TryValidate(new NotificationSettingsInput(null, null, null, null), out var settings, out var errors).Should().BeTrue();

        errors.Should().BeEmpty();
        settings.Should().Be(new ValidNotificationSettings(DayOfWeek.Monday, 8, "Europe/Paris", 5));
        var defaults = NotificationSettings.Defaults(Tenant);
        defaults.ReportDay.Should().Be(DayOfWeek.Monday);
        defaults.AnomalyFactor.Should().Be(5);
    }

    [Fact]
    public void EachField_IsChecked()
    {
        NotificationSettings.TryValidate(new NotificationSettingsInput("lundi", 24, "Mars/Olympus", 1), out _, out var errors).Should().BeFalse();

        errors.Keys.Should().BeEquivalentTo("reportDay", "reportHour", "reportTimeZone", "anomalyFactor");
    }

    [Fact]
    public void TheLatestSlot_IsTheLastReportTime_InTheTimeZone()
    {
        var settings = Settings("friday", 18, "Europe/Paris");

        // Friday 2026-12-11 18:00 in Paris is 17:00 UTC (winter time).
        settings.LatestSlot(new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero)).Should().Be(new DateTimeOffset(2026, 12, 11, 17, 0, 0, TimeSpan.Zero));
        settings.LatestSlot(new DateTimeOffset(2026, 12, 11, 17, 0, 0, TimeSpan.Zero)).Should().Be(new DateTimeOffset(2026, 12, 11, 17, 0, 0, TimeSpan.Zero));
        // One minute before: the week before.
        settings.LatestSlot(new DateTimeOffset(2026, 12, 11, 16, 59, 0, TimeSpan.Zero)).Should().Be(new DateTimeOffset(2026, 12, 4, 17, 0, 0, TimeSpan.Zero));
        // Summer time: 16:00 UTC.
        settings.LatestSlot(new DateTimeOffset(2026, 7, 11, 0, 0, 0, TimeSpan.Zero)).Should().Be(new DateTimeOffset(2026, 7, 10, 16, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public void AnHourSkippedBySummerTime_IsReadOneHourLater()
    {
        // Sunday 2026-03-29 02:00 does not exist in Paris: 03:00 summer time, 01:00 UTC.
        var settings = Settings("sunday", 2, "Europe/Paris");

        settings.LatestSlot(new DateTimeOffset(2026, 3, 29, 12, 0, 0, TimeSpan.Zero)).Should().Be(new DateTimeOffset(2026, 3, 29, 1, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public void AReport_IsDueOnce_AndNotPastItsGrace()
    {
        var settings = Settings("monday", 8, "UTC");
        var slot = new DateTimeOffset(2026, 12, 14, 8, 0, 0, TimeSpan.Zero);

        settings.DueReport(slot.AddMinutes(-1)).Should().BeNull("the slot of the week before is too old");
        settings.DueReport(slot.AddMinutes(10)).Should().Be(slot);
        settings.MarkReported(slot);
        settings.DueReport(slot.AddMinutes(20)).Should().BeNull();
        settings.DueReport(slot.AddDays(7).AddMinutes(1)).Should().Be(slot.AddDays(7));
        settings.DueReport(slot.AddDays(8).AddMinutes(1)).Should().BeNull("a server down for a day skips the report");
    }

    [Theory]
    [InlineData(DayOfWeek.Monday, "monday")]
    [InlineData(DayOfWeek.Sunday, "sunday")]
    public void TheDays_HaveTheirApiName(DayOfWeek day, string name)
    {
        NotificationSettings.DayName(day).Should().Be(name);
        NotificationSettings.TryParseDay(name, out var parsed).Should().BeTrue();
        parsed.Should().Be(day);
    }

    private static NotificationSettings Settings(string day, int hour, string zone)
    {
        NotificationSettings.TryValidate(new NotificationSettingsInput(day, hour, zone, null), out var valid, out _).Should().BeTrue();
        var settings = NotificationSettings.Defaults(Tenant);
        settings.Apply(valid!, DateTimeOffset.UnixEpoch);
        return settings;
    }
}
