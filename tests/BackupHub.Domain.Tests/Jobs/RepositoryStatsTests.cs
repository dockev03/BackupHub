using BackupHub.Domain.Jobs;

namespace BackupHub.Domain.Tests.Jobs;

public sealed class RepositoryStatsTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 10, 21, 0, 0, TimeSpan.FromHours(1));

    [Fact]
    public void TryCreate_KeepsTheAgentsFigures_InUtc()
    {
        var stats = RepositoryStats.TryCreate(Guid.CreateVersion7(), Guid.CreateVersion7(), At, 5, 8, 12, 15, 14, 1, 0);

        stats.Should().NotBeNull();
        stats!.CollectedAt.Offset.Should().Be(TimeSpan.Zero);
        stats.CollectedAt.Should().Be(At);
        stats.StoredBytes.Should().Be(5);
        stats.UncompressedBytes.Should().Be(8);
        stats.SnapshotCount.Should().Be(12);
        stats.QuotaTotalBytes.Should().Be(15);
        stats.QuotaUsedBytes.Should().Be(14);
        stats.QuotaFreeBytes.Should().Be(1);
        stats.QuotaTrashedBytes.Should().Be(0);
    }

    [Fact]
    public void TryCreate_WithoutQuota_LeavesItUnknown()
    {
        var stats = RepositoryStats.TryCreate(Guid.CreateVersion7(), Guid.CreateVersion7(), At, 5, 8, 12, null, null, null, null);

        stats!.QuotaTotalBytes.Should().BeNull();
        stats.QuotaUsedBytes.Should().BeNull();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4)]
    public void TryCreate_RefusesAFigureBeyondA64BitSignedInteger(int field)
    {
        ulong Value(int index) => index == field ? (ulong)long.MaxValue + 1 : 1;

        RepositoryStats.TryCreate(Guid.CreateVersion7(), Guid.CreateVersion7(), At, Value(0), Value(1), Value(2), Value(3), Value(4), Value(5), Value(6))
            .Should().BeNull();
    }

    [Theory]
    [InlineData(14L, 15L, 93.333)]
    [InlineData(0L, 15L, 0d)]
    [InlineData(20L, 15L, 100d)]
    public void UsedPercent_IsTheShareOfTheTotal_Clamped(long used, long total, double expected) =>
        RepositoryStats.UsedPercent(used, total).Should().BeApproximately(expected, 0.001);

    [Theory]
    [InlineData(null, 15L)]
    [InlineData(14L, null)]
    [InlineData(14L, 0L)]
    public void UsedPercent_IsUnknown_WithoutAUsableTotal(long? used, long? total) =>
        RepositoryStats.UsedPercent(used, total).Should().BeNull();
}
