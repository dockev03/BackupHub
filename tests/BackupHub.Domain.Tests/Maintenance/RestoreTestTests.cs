using BackupHub.Domain.Jobs;
using BackupHub.Domain.Maintenance;

namespace BackupHub.Domain.Tests.Maintenance;

/// <summary>Sub-step 07b (F23): a restore test's life and its report.</summary>
public sealed class RestoreTestTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);
    private static readonly string Snapshot = new('c', 64);

    private static RestoreTest Pending() =>
        RestoreTest.Request(Guid.CreateVersion7(), Guid.NewGuid(), Guid.NewGuid(), 3, OperationTrigger.Manual, Guid.NewGuid(), Now);

    private static RestoreTestFile File(string path, RestoreTestFileResult result) => new(Snapshot, path, 10, result);

    [Theory]
    [InlineData(0)]
    [InlineData(101)]
    public void TheSample_HasOneTo100Files(int size)
    {
        var request = () => RestoreTest.Request(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), size, OperationTrigger.Manual, null, Now);

        request.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void IdenticalAndVerifiedFiles_Pass()
    {
        var test = Pending();

        test.Finish(
            OperationStatus.Succeeded, Now.AddMinutes(1), 1000, null,
            new RestoreTestFindings(Snapshot, 42, [File("/srv/a", RestoreTestFileResult.Identical), File("/srv/b", RestoreTestFileResult.Verified)], false),
            Now.AddMinutes(1)).Should().BeTrue();

        test.Passed.Should().BeTrue();
        test.SnapshotId.Should().Be(Snapshot);
        test.CandidateFiles.Should().Be(42);
        test.Files.Should().HaveCount(2);
    }

    [Theory]
    [InlineData(RestoreTestFileResult.Different)]
    [InlineData(RestoreTestFileResult.Missing)]
    public void ADifferentOrMissingFile_Fails(RestoreTestFileResult result)
    {
        var test = Pending();

        test.Finish(OperationStatus.Succeeded, Now, null, null, new RestoreTestFindings(Snapshot, 2, [File("/srv/a", RestoreTestFileResult.Identical), File("/srv/b", result)], false), Now);

        test.Passed.Should().BeFalse();
    }

    [Fact]
    public void TemporaryFilesLeftBehind_OrAnEmptySample_Fail()
    {
        var left = Pending();
        left.Finish(OperationStatus.Succeeded, Now, null, null, new RestoreTestFindings(Snapshot, 1, [File("/srv/a", RestoreTestFileResult.Identical)], true), Now);
        var empty = Pending();
        empty.Finish(OperationStatus.Succeeded, Now, null, null, new RestoreTestFindings(Snapshot, 0, [], false), Now);

        left.Passed.Should().BeFalse();
        left.TemporaryFilesLeft.Should().BeTrue();
        empty.Passed.Should().BeFalse();
    }

    [Fact]
    public void AnInvalidEntry_IsDropped_AndTheTestDoesNotPass()
    {
        var test = Pending();

        test.Finish(
            OperationStatus.Succeeded, Now, null, null,
            new RestoreTestFindings(Snapshot, 2, [File("/srv/a", RestoreTestFileResult.Identical), File("relative\npath", RestoreTestFileResult.Identical)], false),
            Now);

        test.Files.Should().ContainSingle().Which.Path.Should().Be("/srv/a");
        test.Passed.Should().BeFalse("a report the server cannot read entirely is no proof");
    }

    [Fact]
    public void AJob_TestsTenFilesWeekly_ByDefault_AndTheSettingsAreBounded()
    {
        RestoreTestSettings.Default.Should().Be(new RestoreTestSettings(true, 7, 10));
        RestoreTestSettings.TryValidate(0, 10, out var interval).Should().BeFalse();
        interval.Should().ContainKey("intervalDays");
        RestoreTestSettings.TryValidate(7, 101, out var sample).Should().BeFalse();
        sample.Should().ContainKey("sampleSize");
    }

    [Fact]
    public void ChangingTheSettings_DoesNotChangeTheScheduleRevision()
    {
        JobSettings.TryCreate("Documents", true, Jobs.TestSources.Paths("/srv/docs"), [], false, out var settings, out _).Should().BeTrue();
        var job = BackupJob.Create(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), settings!, Now);
        var revision = job.Revision;

        job.ConfigureRestoreTest(new RestoreTestSettings(false, 14, 20));

        job.RestoreTest.Should().Be(new RestoreTestSettings(false, 14, 20));
        job.Revision.Should().Be(revision);
    }
}
