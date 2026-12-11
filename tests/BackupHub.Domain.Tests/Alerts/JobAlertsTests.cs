using BackupHub.Domain.Alerts;

namespace BackupHub.Domain.Tests.Alerts;

public sealed class JobAlertsTests
{
    [Fact]
    public void WithoutInput_TheDefaultsApply_FailureAndLateOn_SuccessOff_NobodyListed()
    {
        JobAlerts.TryCreate(null, out var alerts, out var errors).Should().BeTrue();

        errors.Should().BeEmpty();
        alerts.OnFailure.Should().BeTrue();
        alerts.OnSuccess.Should().BeFalse();
        alerts.OnLate.Should().BeTrue();
        alerts.Recipients.Should().BeEmpty();
        alerts.LateAfterHours.Should().BeNull();
    }

    [Fact]
    public void Recipients_AreTrimmed_AndDeduplicatedWithoutCase()
    {
        var input = new JobAlertsInput(null, null, null, ["  Ops@Example.test ", "ops@example.test", "boss@example.test"], null);

        JobAlerts.TryCreate(input, out var alerts, out _).Should().BeTrue();

        alerts.Recipients.Should().Equal("Ops@Example.test", "boss@example.test");
    }

    [Theory]
    [InlineData("nope")]
    [InlineData("a@b")]
    [InlineData("Name <a@example.test>")]
    [InlineData("a@example.test, b@example.test")]
    [InlineData("a@example.test\r\nBcc: x@example.test")]
    [InlineData("")]
    public void ARecipient_ThatIsNotAPlainAddress_IsRefused(string recipient)
    {
        JobAlerts.TryCreate(new JobAlertsInput(null, null, null, [recipient], null), out _, out var errors).Should().BeFalse();

        errors.Should().ContainKey("alerts.recipients");
    }

    [Fact]
    public void MoreThanTenRecipients_AreRefused()
    {
        var many = Enumerable.Range(0, JobAlerts.MaxRecipients + 1).Select(i => $"u{i}@example.test").ToArray<string?>();

        JobAlerts.TryCreate(new JobAlertsInput(null, null, null, many, null), out _, out var errors).Should().BeFalse();

        errors.Should().ContainKey("alerts.recipients");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    [InlineData(JobAlerts.LateAfterMaxHours + 1)]
    public void ALateDelay_OutOfRange_IsRefused(int hours)
    {
        JobAlerts.TryCreate(new JobAlertsInput(null, null, null, null, hours), out _, out var errors).Should().BeFalse();

        errors.Should().ContainKey("alerts.lateAfterHours");
    }

    [Fact]
    public void TheLateDelay_IsTwoPeriodsByDefault_OrTheJobsOwnHours()
    {
        var period = TimeSpan.FromMinutes(5);

        JobAlerts.Default.LateAfter(period, JobAlerts.DefaultLateFactor).Should().Be(TimeSpan.FromMinutes(10));
        JobAlerts.Default.LateAfter(period, 3).Should().Be(TimeSpan.FromMinutes(15));
        JobAlerts.Restore(true, false, true, [], 30).LateAfter(period, 2).Should().Be(TimeSpan.FromHours(30));
    }

    [Fact]
    public void TheThresholds_AreValidated_AndKept()
    {
        var now = DateTimeOffset.UtcNow;
        var thresholds = AlertThresholds.Create(Guid.CreateVersion7());

        AlertThresholds.TryValidate(49, 2, out _).Should().BeFalse();
        AlertThresholds.TryValidate(85, 0, out var errors).Should().BeFalse();
        errors.Should().ContainKey("lateFactor");
        AlertThresholds.TryValidate(null, null, out _).Should().BeTrue();
        thresholds.Apply(90, 3, now);
        thresholds.QuotaWarningPercent.Should().Be(90);
        thresholds.LateFactor.Should().Be(3);
    }
}
