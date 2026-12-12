using BackupHub.Domain.Jobs;
using BackupHub.Domain.Maintenance;

namespace BackupHub.Domain.Tests.Maintenance;

/// <summary>Sub-step 07b (F20): an integrity check's life, its findings and when the maintenance pass starts one.</summary>
public sealed class IntegrityCheckTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);
    private static readonly string Pack = new('a', 64);

    private static IntegrityCheck Pending(int percent = 5) =>
        IntegrityCheck.Request(Guid.CreateVersion7(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), percent, OperationTrigger.Scheduled, null, Now);

    [Theory]
    [InlineData(-1)]
    [InlineData(101)]
    public void ThePercentage_IsBetween0And100(int percent)
    {
        var request = () => Pending(percent);

        request.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void ACheckThatRan_WithoutErrors_IsHealthy()
    {
        var check = Pending();
        check.Seen(Now.AddSeconds(1), Now.AddSeconds(1)).Should().BeTrue();

        check.Finish(OperationStatus.Succeeded, Now.AddMinutes(3), 180_000, null, new IntegrityFindings(false, 0, [], []), Now.AddMinutes(3)).Should().BeTrue();

        check.Status.Should().Be(OperationStatus.Succeeded);
        check.Damaged.Should().BeFalse();
        check.ErrorCount.Should().Be(0);
        check.DurationMs.Should().Be(180_000);
    }

    [Fact]
    public void ACheckThatRan_WithErrors_IsDamaged_AndKeepsBoundedCleanFindings()
    {
        var check = Pending();
        var errors = Enumerable.Range(0, 30).Select(i => $"pack {i} contains errors\0").ToList();
        errors.Add(new string('x', 5000));
        var packs = new[] { Pack, Pack, "not-a-pack", new string('b', 64) };

        check.Finish(OperationStatus.Succeeded, Now.AddMinutes(1), 60_000, null, new IntegrityFindings(false, 2, packs, errors), Now.AddMinutes(1));

        check.Damaged.Should().BeTrue("restic counted errors");
        check.BrokenPacks.Should().Equal(Pack, new string('b', 64));
        check.Errors.Should().HaveCount(IntegrityCheck.MaxErrors).And.OnlyContain(e => !e.Contains('\0', StringComparison.Ordinal));
    }

    [Fact]
    public void ABrokenPack_AloneMakesTheRepositoryDamaged()
    {
        var check = Pending();

        check.Finish(OperationStatus.Succeeded, Now, null, null, new IntegrityFindings(false, 0, [Pack], []), Now);

        check.Damaged.Should().BeTrue();
    }

    [Fact]
    public void AFailedCheck_SaysNothingOfTheRepository_AndTheEndIsAppliedOnce()
    {
        var check = Pending();

        check.Finish(OperationStatus.Failed, Now.AddMinutes(1), null, "The repository is locked.", null, Now.AddMinutes(1)).Should().BeTrue();
        check.Finish(OperationStatus.Succeeded, Now.AddMinutes(2), null, null, new IntegrityFindings(true, 1, [], []), Now.AddMinutes(2)).Should().BeFalse();

        check.Status.Should().Be(OperationStatus.Failed);
        check.Damaged.Should().BeNull();
        check.Message.Should().Be("The repository is locked.");
    }

    [Fact]
    public void ASilentCheck_IsLost_AndLateNewsRevivesIt()
    {
        var check = Pending();

        check.MarkLostIfSilent(Now.AddMinutes(10), Now.AddMinutes(11)).Should().BeTrue();
        check.Status.Should().Be(OperationStatus.Lost);
        check.Seen(Now.AddMinutes(12), Now.AddMinutes(12)).Should().BeTrue();
        check.Status.Should().Be(OperationStatus.Running);
    }

    [Fact]
    public void ACheckTheAgentDidNotTake_Fails_WithTheReason()
    {
        var check = Pending();

        check.MarkNotStarted("The agent is offline.", Now).Should().BeTrue();

        check.Status.Should().Be(OperationStatus.Failed);
        check.Message.Should().Be("The agent is offline.");
    }

    [Fact]
    public void TheRepository_IsCheckedWeekly_On5Percent_ByDefault()
    {
        var repository = Repository.Create(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "backups", "payload", Now);

        repository.Integrity.Should().Be(IntegritySettings.Default);
        IntegritySettings.Default.Should().Be(new IntegritySettings(true, 7, 5, false));
    }

    [Theory]
    [InlineData(0, 5, "intervalDays")]
    [InlineData(91, 5, "intervalDays")]
    [InlineData(7, -1, "subsetPercent")]
    [InlineData(7, 101, "subsetPercent")]
    public void TheSettings_AreBounded(int interval, int percent, string field)
    {
        IntegritySettings.TryValidate(interval, percent, out var errors).Should().BeFalse();

        errors.Should().ContainKey(field);
    }

    [Fact]
    public void AMonthlyFullCheck_ReadsEverything_UntilOneSucceededThisMonth()
    {
        var settings = new IntegritySettings(true, 7, 5, true);

        settings.PercentFor(null, Now).Should().Be(100);
        settings.PercentFor(new DateTimeOffset(2026, 11, 30, 23, 0, 0, TimeSpan.Zero), Now).Should().Be(100);
        settings.PercentFor(new DateTimeOffset(2026, 12, 1, 0, 30, 0, TimeSpan.Zero), Now).Should().Be(5);
        (settings with { FullMonthly = false }).PercentFor(null, Now).Should().Be(5);
    }
}
