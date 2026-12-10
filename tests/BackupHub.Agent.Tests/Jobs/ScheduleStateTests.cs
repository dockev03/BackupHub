using BackupHub.Agent.Jobs;
using BackupHub.Contracts.V1;

namespace BackupHub.Agent.Tests.Jobs;

/// <summary>Phase 05, sub-step 05a-1: the agent keeps the latest well-formed schedule and announces its revision.</summary>
public sealed class ScheduleStateTests
{
    private static readonly string Revision = new string('0', 31) + "f";

    private static SyncSchedule Schedule(string revision, params string[] jobIds)
    {
        var schedule = new SyncSchedule { Revision = revision };
        schedule.Jobs.Add(jobIds.Select(id => new JobDefinition { JobId = id }));
        return schedule;
    }

    [Fact]
    public void ANewState_HasNoRevision_AndNoJob()
    {
        var state = new ScheduleState();

        state.Revision.Should().BeEmpty();
        state.Jobs.Should().BeEmpty();
    }

    [Fact]
    public void AWellFormedSchedule_ReplacesTheCurrentOne()
    {
        var state = new ScheduleState();
        state.TryApply(Schedule(Revision, Guid.NewGuid().ToString(), Guid.NewGuid().ToString()), out _).Should().BeTrue();

        var second = new string('1', 32);
        state.TryApply(Schedule(second), out var error).Should().BeTrue(error);

        state.Revision.Should().Be(second);
        state.Jobs.Should().BeEmpty("a schedule is complete: a job missing from it is deleted");
    }

    [Theory]
    [InlineData("")]
    [InlineData("0123")]
    [InlineData("0000000000000000000000000000000G")]
    [InlineData("0000000000000000000000000000000A")]
    [InlineData("000000000000000000000000000000000")]
    public void ARevisionOtherThan32LowercaseHexCharacters_IsRefused(string revision)
    {
        var state = new ScheduleState();

        state.TryApply(Schedule(revision), out var error).Should().BeFalse();

        error.Should().NotBeEmpty();
        state.Revision.Should().BeEmpty();
    }

    [Fact]
    public void AnInvalidOrRepeatedJobId_IsRefused_AndTheCurrentScheduleKept()
    {
        var state = new ScheduleState();
        var id = Guid.NewGuid().ToString();
        state.TryApply(Schedule(Revision, id), out _).Should().BeTrue();

        state.TryApply(Schedule(new string('2', 32), id, id), out _).Should().BeFalse();
        state.TryApply(Schedule(new string('3', 32), "../etc/passwd"), out _).Should().BeFalse();

        state.Revision.Should().Be(Revision);
        state.Jobs.Should().ContainSingle().Which.JobId.Should().Be(id);
    }

    [Fact]
    public void TooManyJobs_AreRefused()
    {
        var state = new ScheduleState();

        state.TryApply(Schedule(Revision, [.. Enumerable.Range(0, ScheduleState.MaxJobs + 1).Select(_ => Guid.NewGuid().ToString())]), out _).Should().BeFalse();
    }
}
