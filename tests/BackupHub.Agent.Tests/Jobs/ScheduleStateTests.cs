using BackupHub.Agent.Jobs;
using BackupHub.Contracts.V1;
using Microsoft.Extensions.Logging.Abstractions;

namespace BackupHub.Agent.Tests.Jobs;

/// <summary>
/// Phase 05, sub-steps 05a-1 and 05a-2: the agent keeps the latest well-formed schedule, stores it on disk and reads it
/// back at start, so that it announces the same revision in <c>Hello</c> after a restart.
/// </summary>
public sealed class ScheduleStateTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("bh-schedule-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private ScheduleState Stored() => new(new ScheduleStore(_directory), NullLogger<ScheduleState>.Instance);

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

    [Fact]
    public void AnAcceptedSchedule_IsStored_AndReadBackAfterARestart()
    {
        var id = Guid.NewGuid().ToString();
        var schedule = Schedule(Revision, id);
        schedule.Jobs[0].Cron = "*/5 * * * *";
        schedule.Jobs[0].Timezone = "Europe/Paris";
        Stored().TryApply(schedule, out _).Should().BeTrue();

        var restarted = Stored();

        restarted.Revision.Should().Be(Revision, "Hello announces it: the server sends nothing if it did not change");
        restarted.Jobs.Should().ContainSingle().Which.Should().Be(schedule.Jobs[0]);
        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(Path.Combine(_directory, ScheduleStore.FileName)).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Fact]
    public void ARefusedSchedule_DoesNotReplaceTheStoredOne()
    {
        Stored().TryApply(Schedule(Revision, Guid.NewGuid().ToString()), out _).Should().BeTrue();
        Stored().TryApply(Schedule("bad"), out _).Should().BeFalse();

        Stored().Revision.Should().Be(Revision);
    }

    [Fact]
    public void AnUnreadableStoredSchedule_IsIgnored_TheServerSendsItAgain()
    {
        File.WriteAllBytes(Path.Combine(_directory, ScheduleStore.FileName), [0xFF, 0xFF, 0xFF, 0x01]);

        var state = Stored();

        state.Revision.Should().BeEmpty();
        state.TryApply(Schedule(Revision), out _).Should().BeTrue("the next schedule replaces the file");
        Stored().Revision.Should().Be(Revision);
    }

    [Fact]
    public void AStoredScheduleThatBreaksTheRules_IsIgnored()
    {
        var id = Guid.NewGuid().ToString();
        new ScheduleStore(_directory).Save(Schedule(Revision, id, id));

        Stored().Revision.Should().BeEmpty();
    }

    [Fact]
    public void Changed_IsRaised_OnlyForAnAcceptedSchedule()
    {
        var state = new ScheduleState();
        var raised = 0;
        state.Changed += (_, _) => raised++;

        state.TryApply(Schedule("bad"), out _);
        state.TryApply(Schedule(Revision), out _);

        raised.Should().Be(1);
    }
}
