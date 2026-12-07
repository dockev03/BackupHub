using BackupHub.Domain.Audit;

namespace BackupHub.Domain.Tests;

public sealed class AuditEntryTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 15, 0, 0, TimeSpan.FromHours(1));

    [Fact]
    public void Create_StoresUtcTime_AndDetailsAsJson()
    {
        var entry = AuditEntry.Create(Now, AuditAction.LoginFailed, success: false, target: "admin",
            details: new Dictionary<string, string> { ["stage"] = "password" });

        entry.Timestamp.Offset.Should().Be(TimeSpan.Zero);
        entry.Timestamp.Should().Be(Now);
        entry.Details.Should().Be("{\"stage\":\"password\"}");
        entry.GetDetails().Should().Equal(new Dictionary<string, string> { ["stage"] = "password" });
        entry.Id.Version.Should().Be(7, "time-ordered ids keep the log in insertion order");
    }

    [Fact]
    public void Create_WithoutDetails_StoresNull()
    {
        var entry = AuditEntry.Create(Now, AuditAction.Logout, success: true, details: new Dictionary<string, string>());

        entry.Details.Should().BeNull();
        entry.GetDetails().Should().BeEmpty();
    }

    [Fact]
    public void Create_TruncatesLongTargets()
    {
        var entry = AuditEntry.Create(Now, AuditAction.LoginFailed, success: false, target: new string('x', 1000));

        entry.Target.Should().HaveLength(AuditEntry.TargetMaxLength);
    }

    [Fact]
    public void Create_RefusesAnUndefinedAction()
    {
        var act = () => AuditEntry.Create(Now, (AuditAction)999, success: true);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }
}
