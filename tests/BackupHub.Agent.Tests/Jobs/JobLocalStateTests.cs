using BackupHub.Agent.Jobs;
using Microsoft.Extensions.Logging.Abstractions;

namespace BackupHub.Agent.Tests.Jobs;

/// <summary>Phase 05, sub-step 05a-2: the agent's own history of its jobs (catch-up, weekly prune), kept across restarts.</summary>
public sealed class JobLocalStateTests : IDisposable
{
    private static readonly Guid JobA = Guid.Parse("0193c6a4-0000-7000-8000-0000000000aa");
    private static readonly Guid JobB = Guid.Parse("0193c6a4-0000-7000-8000-0000000000bb");
    private static readonly DateTimeOffset At = new(2026, 12, 10, 10, 0, 0, TimeSpan.Zero);

    private readonly string _directory = Directory.CreateTempSubdirectory("bh-history-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private JobLocalState Stored() => new(_directory, NullLogger<JobLocalState>.Instance);

    [Fact]
    public void TheHistory_IsKeptAcrossARestart()
    {
        var state = Stored();
        state.Track([JobA, JobB], At);
        state.RecordSuccess(JobA, At.AddHours(1), pruned: true);
        state.RecordSuccess(JobA, At.AddHours(2), pruned: false);

        var restarted = Stored();

        restarted.Get(JobA).Should().Be(new JobHistory(At, At.AddHours(2), At.AddHours(1)));
        restarted.Get(JobB).Should().Be(new JobHistory(At));
        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(Path.Combine(_directory, JobLocalState.FileName)).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Fact]
    public void Track_KeepsKnownJobs_StartsNewOnes_AndForgetsRemovedOnes()
    {
        var state = Stored();
        state.Track([JobA], At);

        state.Track([JobA, JobB], At.AddDays(1));
        state.Get(JobA)!.FirstSeen.Should().Be(At);
        state.Get(JobB)!.FirstSeen.Should().Be(At.AddDays(1));

        state.Track([JobB], At.AddDays(2));
        Stored().Get(JobA).Should().BeNull();
    }

    [Fact]
    public void AnUnreadableFile_StartsFromAnEmptyHistory()
    {
        File.WriteAllText(Path.Combine(_directory, JobLocalState.FileName), "{ not json");

        var state = Stored();

        state.Get(JobA).Should().BeNull();
        state.RecordSuccess(JobA, At, pruned: false);
        Stored().Get(JobA)!.LastSuccess.Should().Be(At);
    }
}
