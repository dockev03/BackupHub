using BackupHub.Domain.Restores;

namespace BackupHub.Domain.Tests.Restores;

/// <summary>Sub-step 07a-2 (F21, F25): the checks on a file restore's fields and its life.</summary>
public sealed class FileRestoreTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 23, 30, 0, TimeSpan.FromHours(-2));
    private static readonly Guid Source = Guid.NewGuid();

    private static FileRestore Pending(Guid? target = null, params string[] paths) => FileRestore.Request(
        Guid.CreateVersion7(), Guid.NewGuid(), Source, target ?? Source, "0a1b2c3d", paths, Guid.NewGuid(), Now);

    [Theory]
    [InlineData("0a1b2c3d", true)]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", true)]
    [InlineData("latest", false)]
    [InlineData("0a1b2c3", false)]
    [InlineData("0A1B2C3D", false)]
    [InlineData("--target=x", false)]
    [InlineData("0a1b2c3d\n", false)]
    [InlineData(null, false)]
    public void ASnapshot_IsAnHexadecimalId_NeverLatest(string? snapshot, bool valid)
    {
        FileRestore.IsSnapshotId(snapshot).Should().Be(valid);
    }

    [Theory]
    [InlineData("/srv/docs", true)]
    [InlineData("/srv/docs/a file.txt", true)]
    [InlineData("/C/Users/alice/Documents", true)]
    [InlineData("/", false)]
    [InlineData("srv/docs", false)]
    [InlineData("/srv/docs/", false)]
    [InlineData("/srv//docs", false)]
    [InlineData("/srv/./docs", false)]
    [InlineData("/srv/../etc", false)]
    [InlineData("/srv/*", false)]
    [InlineData("/srv/a?", false)]
    [InlineData("/srv/[ab]", false)]
    [InlineData("/srv/a\\b", false)]
    [InlineData("/srv/a\nb", false)]
    [InlineData("/srv/a\0b", false)]
    [InlineData(null, false)]
    public void APath_IsAnAbsoluteTreePath_NeverAPattern(string? path, bool valid)
    {
        FileRestore.IsRestorablePath(path).Should().Be(valid);
    }

    [Fact]
    public void APathTooLong_IsRefused()
    {
        FileRestore.IsRestorablePath("/" + new string('a', FileRestore.PathMaxLength)).Should().BeFalse();
    }

    [Fact]
    public void ARequest_IsPending_WithDistinctPaths_AndKnowsWhetherItCrossesAgents()
    {
        var same = Pending(null, "/srv/a", "/srv/b", "/srv/a");
        var cross = Pending(Guid.NewGuid());

        same.Status.Should().Be(FileRestoreStatus.Pending);
        same.Paths.Should().Equal("/srv/a", "/srv/b");
        same.RequestedAt.Should().Be(Now.ToUniversalTime());
        same.CrossAgent.Should().BeFalse();
        cross.CrossAgent.Should().BeTrue();
        cross.Paths.Should().BeEmpty("no path: the whole snapshot");
    }

    [Fact]
    public void ARequest_RefusesABadSnapshot_OrBadPaths()
    {
        var latest = () => FileRestore.Request(Guid.NewGuid(), Guid.NewGuid(), Source, Source, "latest", [], Guid.NewGuid(), Now);
        var pattern = () => Pending(null, "/srv/*");
        var tooMany = () => Pending(null, [.. Enumerable.Range(0, FileRestore.MaxPaths + 1).Select(i => $"/srv/{i}")]);

        latest.Should().Throw<ArgumentException>();
        pattern.Should().Throw<ArgumentException>();
        tooMany.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void OnlyTheTargetAgent_AndTheJob_MatchTheEvents()
    {
        var target = Guid.NewGuid();
        var restore = Pending(target);

        restore.Matches(restore.JobId, target).Should().BeTrue();
        restore.Matches(restore.JobId, Source).Should().BeFalse("the source agent does not run a cross-agent restore");
        restore.Matches(Guid.NewGuid(), target).Should().BeFalse();
    }

    [Fact]
    public void TheFirstFolderNamed_IsKept()
    {
        var restore = Pending();

        restore.Seen(Now, Now, "/var/restore/20261212-013000-0a1b2c3d").Should().BeTrue();
        restore.Seen(Now, Now, "/etc").Should().BeTrue();
        restore.Finish(FileRestoreStatus.Succeeded, Now.AddSeconds(5), 3, 10, 5000, null, "/root", Now).Should().BeTrue();

        restore.Status.Should().Be(FileRestoreStatus.Succeeded);
        restore.RestoreDirectory.Should().Be("/var/restore/20261212-013000-0a1b2c3d");
        restore.EntriesRestored.Should().Be(3);
        restore.BytesRestored.Should().Be(10);
    }

    [Fact]
    public void AFinalState_NeverChanges_AndALostRestore_ComesBackOrEnds()
    {
        var restore = Pending();
        restore.MarkLostIfSilent(Now.AddMinutes(1), Now.AddMinutes(1)).Should().BeTrue();
        restore.Status.Should().Be(FileRestoreStatus.Lost);

        restore.Seen(Now.AddMinutes(2), Now.AddMinutes(2)).Should().BeTrue();
        restore.Status.Should().Be(FileRestoreStatus.Running);
        restore.Finish(FileRestoreStatus.Failed, Now.AddMinutes(3), null, null, null, new string('x', 2000), null, Now.AddMinutes(3)).Should().BeTrue();

        restore.Message.Should().HaveLength(FileRestore.MessageMaxLength);
        restore.Finish(FileRestoreStatus.Succeeded, Now.AddMinutes(4), 1, 1, 1, null, null, Now.AddMinutes(4)).Should().BeFalse();
        restore.Seen(Now.AddMinutes(4), Now.AddMinutes(4)).Should().BeFalse();
        restore.MarkLostIfSilent(Now.AddHours(1), Now.AddHours(1)).Should().BeFalse();
        restore.Status.Should().Be(FileRestoreStatus.Failed);
    }

    [Fact]
    public void OnlyAFinalStatus_EndsARestore()
    {
        var finish = () => Pending().Finish(FileRestoreStatus.Running, Now, null, null, null, null, null, Now);

        finish.Should().Throw<ArgumentOutOfRangeException>();
    }
}
