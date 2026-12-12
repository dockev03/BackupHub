using BackupHub.Domain.Maintenance;

namespace BackupHub.Domain.Tests.Maintenance;

/// <summary>Sub-step 07b (F20, F23): when the maintenance pass starts a periodic operation.</summary>
public sealed class MaintenanceScheduleTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void NeverDone_IsDue()
    {
        MaintenanceSchedule.IsDue(true, 7, null, null, false, Now).Should().BeTrue();
    }

    [Fact]
    public void Disabled_OrAlreadyActive_IsNeverDue()
    {
        MaintenanceSchedule.IsDue(false, 7, null, null, false, Now).Should().BeFalse();
        MaintenanceSchedule.IsDue(true, 7, null, null, true, Now).Should().BeFalse();
    }

    [Fact]
    public void ASuccess_WaitsForTheInterval()
    {
        var success = Now.AddDays(-7).AddMinutes(1);

        MaintenanceSchedule.IsDue(true, 7, success, success, false, Now).Should().BeFalse();
        MaintenanceSchedule.IsDue(true, 7, success, success, false, Now.AddMinutes(1)).Should().BeTrue();
    }

    [Fact]
    public void AFailure_IsRetriedAfterSixHours_NotAtEveryPass()
    {
        var success = Now.AddDays(-30);
        var failure = Now.AddHours(-1);

        MaintenanceSchedule.IsDue(true, 7, success, failure, false, Now).Should().BeFalse();
        MaintenanceSchedule.IsDue(true, 7, success, failure, false, Now.AddHours(5)).Should().BeTrue();
        MaintenanceSchedule.IsDue(true, 7, null, failure, false, Now).Should().BeFalse();
    }
}
