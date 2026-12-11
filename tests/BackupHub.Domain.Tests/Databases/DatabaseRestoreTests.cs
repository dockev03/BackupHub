using BackupHub.Domain.Databases;

namespace BackupHub.Domain.Tests.Databases;

/// <summary>Sub-step 06b (F22): the life of a database restore, its default name and the checks on its fields.</summary>
public sealed class DatabaseRestoreTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 23, 30, 0, TimeSpan.FromHours(-2));

    private static DatabaseRestore Pending(string target = "shop_restore_20261212") => DatabaseRestore.Request(
        Guid.CreateVersion7(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "shop", DatabaseRestore.Latest, Guid.NewGuid(), target, false, Guid.NewGuid(), Now);

    [Fact]
    public void TheDefaultName_CarriesTheUtcDate()
    {
        DatabaseRestore.DefaultTargetName("shop", Now).Should().Be("shop_restore_20261212");
    }

    [Fact]
    public void TheDefaultName_OfALongBase_StaysAValidName()
    {
        var name = DatabaseRestore.DefaultTargetName(new string('a', 64), Now);

        name.Should().HaveLength(DatabaseNames.MaxDatabaseNameLength).And.EndWith("_restore_20261212");
        DatabaseNames.IsDatabaseName(name).Should().BeTrue();
    }

    [Theory]
    [InlineData("latest", true)]
    [InlineData("0a1b2c3d", true)]
    [InlineData("0a1b2c3d0a1b2c3d0a1b2c3d0a1b2c3d0a1b2c3d0a1b2c3d0a1b2c3d0a1b2c3d", true)]
    [InlineData("0a1b2c3", false)]
    [InlineData("0A1B2C3D", false)]
    [InlineData("Latest", false)]
    [InlineData("--tag=x", false)]
    [InlineData(null, false)]
    public void ASnapshot_IsLatestOrAHexadecimalId(string? snapshot, bool valid)
    {
        DatabaseRestore.IsSnapshot(snapshot).Should().Be(valid);
    }

    [Fact]
    public void ARequest_WithAnUnsafeName_IsRefused()
    {
        FluentActions.Invoking(() => Pending("shop`; DROP DATABASE x")).Should().Throw<ArgumentException>();
    }

    [Fact]
    public void ARequest_IsPending_InUtc()
    {
        var restore = Pending();

        restore.Status.Should().Be(DatabaseRestoreStatus.Pending);
        restore.RequestedAt.Offset.Should().Be(TimeSpan.Zero);
        restore.LastSeenAt.Should().Be(restore.RequestedAt);
    }

    [Fact]
    public void Started_ThenSucceeded_KeepsTheFigures_AndAReplayChangesNothing()
    {
        var restore = Pending();

        restore.Seen(Now.AddSeconds(1), Now.AddSeconds(1)).Should().BeTrue();
        restore.Status.Should().Be(DatabaseRestoreStatus.Running);
        restore.Finish(DatabaseRestoreStatus.Succeeded, Now.AddSeconds(5), 4096, 4000, null, Now.AddSeconds(5)).Should().BeTrue();
        restore.Finish(DatabaseRestoreStatus.Failed, Now.AddSeconds(6), null, null, "late", Now.AddSeconds(6)).Should().BeFalse();
        restore.Seen(Now.AddSeconds(7), Now.AddSeconds(7)).Should().BeFalse();

        restore.Status.Should().Be(DatabaseRestoreStatus.Succeeded);
        restore.BytesRestored.Should().Be(4096);
        restore.DurationMs.Should().Be(4000);
        restore.Message.Should().BeNull();
    }

    [Fact]
    public void AFailure_KeepsABoundedMessage_WithoutNul()
    {
        var restore = Pending();

        restore.Finish(DatabaseRestoreStatus.Failed, Now, 12, null, "bad\0" + new string('x', 2000), Now).Should().BeTrue();

        restore.Message!.Length.Should().BeLessThanOrEqualTo(DatabaseRestore.MessageMaxLength);
        restore.Message.Should().NotContain("\0");
        restore.BytesRestored.Should().BeNull();
    }

    [Fact]
    public void OnlyAFinalStatus_EndsARestore()
    {
        FluentActions.Invoking(() => Pending().Finish(DatabaseRestoreStatus.Running, Now, null, null, null, Now)).Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void ASilentRestore_IsLost_ThenComesBackWithNews()
    {
        var restore = Pending();

        restore.MarkLostIfSilent(Now.AddMinutes(-1), Now).Should().BeFalse();
        restore.MarkLostIfSilent(Now.AddMinutes(1), Now.AddMinutes(1)).Should().BeTrue();
        restore.Status.Should().Be(DatabaseRestoreStatus.Lost);
        DatabaseRestore.IsFinal(restore.Status).Should().BeFalse("a lost restore may still report its end");

        restore.Seen(Now.AddMinutes(2), Now.AddMinutes(2)).Should().BeTrue();
        restore.Status.Should().Be(DatabaseRestoreStatus.Running);
        restore.FinishedAt.Should().BeNull();
    }

    [Fact]
    public void Matches_TheJobAndAgentOfTheRestore()
    {
        var restore = Pending();

        restore.Matches(restore.JobId, restore.AgentId).Should().BeTrue();
        restore.Matches(Guid.NewGuid(), restore.AgentId).Should().BeFalse();
        restore.Matches(restore.JobId, Guid.NewGuid()).Should().BeFalse();
    }
}
