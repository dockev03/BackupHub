using BackupHub.Domain.Jobs;

namespace BackupHub.Domain.Tests.Jobs;

public sealed class RetentionPolicyTests
{
    [Fact]
    public void NoInput_KeepsEverything_AndPrunesWeekly()
    {
        RetentionPolicy.TryCreate(null, out var policy, out var errors).Should().BeTrue();

        policy.Should().Be(RetentionPolicy.KeepAll);
        policy.KeepsEverything.Should().BeTrue();
        policy.Prune.Should().Be(PruneMode.Weekly);
        errors.Should().BeEmpty();
    }

    [Fact]
    public void TheCounts_AndTheMode_AreKept()
    {
        RetentionPolicy.TryCreate(new RetentionInput(3, 7, 4, 12, 2, "eachRun"), out var policy, out _).Should().BeTrue();

        policy.KeepLast.Should().Be(3);
        policy.KeepDaily.Should().Be(7);
        policy.KeepWeekly.Should().Be(4);
        policy.KeepMonthly.Should().Be(12);
        policy.KeepYearly.Should().Be(2);
        policy.Prune.Should().Be(PruneMode.EachRun);
        policy.KeepsEverything.Should().BeFalse();
        RetentionPolicy.ModeName(policy.Prune).Should().Be("eachRun");
    }

    [Fact]
    public void AbsentCounts_MeanZero()
    {
        RetentionPolicy.TryCreate(new RetentionInput(5, null, null, null, null, null), out var policy, out _).Should().BeTrue();

        policy.KeepLast.Should().Be(5);
        policy.KeepDaily.Should().Be(0);
        policy.Prune.Should().Be(PruneMode.Weekly);
    }

    [Fact]
    public void EveryInvalidField_IsReported()
    {
        RetentionPolicy.TryCreate(new RetentionInput(-1, 10_001, 0, -5, RetentionPolicy.MaxKeep, "daily"), out var policy, out var errors).Should().BeFalse();

        policy.Should().Be(RetentionPolicy.KeepAll);
        errors.Keys.Should().BeEquivalentTo("retention.keepLast", "retention.keepDaily", "retention.keepMonthly", "retention.pruneMode");
    }

    [Fact]
    public void AJob_StoresItsPolicy_FieldByField()
    {
        JobSettings.TryCreate("Documents", true, TestSources.Paths("/srv/docs"), [], false, out var settings, out _).Should().BeTrue();
        RetentionPolicy.TryCreate(new RetentionInput(1, 2, 3, 4, 5, "eachRun"), out var policy, out _).Should().BeTrue();

        var job = BackupJob.Create(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), settings! with { Retention = policy }, DateTimeOffset.UnixEpoch);

        job.Retention.Should().Be(policy);
        job.Update(settings, DateTimeOffset.UnixEpoch);
        job.Retention.Should().Be(RetentionPolicy.KeepAll);
    }
}
