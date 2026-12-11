using System.Collections.Concurrent;
using BackupHub.Agent.Jobs;
using BackupHub.Contracts.V1;
using Microsoft.Extensions.Logging.Abstractions;

namespace BackupHub.Agent.Tests.Jobs;

/// <summary>
/// Phase 05, sub-step 05a-2: the agent runs its scheduled jobs on its own clock; a job due during a run waits, once;
/// a job that missed a run while the agent was stopped runs once at start when it catches up.
/// </summary>
public sealed class JobSchedulerTests
{
    private static readonly Guid JobA = Guid.Parse("0193c6a4-0000-7000-8000-0000000000aa");
    private static readonly Guid JobB = Guid.Parse("0193c6a4-0000-7000-8000-0000000000bb");
    private static readonly DateTimeOffset Start = new(2026, 12, 10, 10, 2, 0, TimeSpan.Zero);

    private readonly ScheduleState _schedule = new();
    private readonly FakeStarter _runs = new();
    private readonly JobLocalState _history = new();
    private readonly CurrentJobSecretsClient _secrets = new();
    private int _revision;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private JobScheduler Scheduler(TimeProvider? time = null) =>
        new(_schedule, _runs, _history, _secrets, time ?? TimeProvider.System, NullLogger<JobScheduler>.Instance);

    private static JobDefinition Job(Guid id, string cron = "*/5 * * * *", bool enabled = true, bool catchUp = true, string timeZone = "UTC") => new()
    {
        JobId = id.ToString("D"),
        Name = "Job",
        Enabled = enabled,
        Cron = cron,
        Timezone = timeZone,
        CatchUp = catchUp,
        Sources = { new JobSource { Path = new PathSource { Path = "/data" } } },
    };

    private void Apply(params JobDefinition[] jobs)
    {
        var schedule = new SyncSchedule { Revision = (++_revision).ToString("x32", System.Globalization.CultureInfo.InvariantCulture) };
        schedule.Jobs.Add(jobs);
        _schedule.TryApply(schedule, out var error).Should().BeTrue(error);
    }

    [Fact]
    public void AJobEveryFiveMinutes_RunsAtEachOccurrence_WithoutIntervention()
    {
        Apply(Job(JobA));
        var scheduler = Scheduler();

        scheduler.Tick(Start).Should().Be(Start.AddMinutes(1), "a minute at most");
        scheduler.Tick(Start.AddSeconds(150)).Should().Be(Start.AddMinutes(3), "then until 10:05");
        _runs.Started.Should().BeEmpty();

        scheduler.Tick(Start.AddMinutes(3));
        _runs.End();
        scheduler.Tick(Start.AddMinutes(8));
        _runs.End();

        _runs.Started.Should().Equal((JobA, RunTrigger.Scheduled), (JobA, RunTrigger.Scheduled));
        scheduler.NextOccurrence(JobA).Should().Be(Start.AddMinutes(13));
    }

    [Fact]
    public void TheLoop_NeverSleepsLongerThanAMinute()
    {
        Apply(Job(JobA, "0 3 * * *"));

        Scheduler().Tick(Start).Should().Be(Start + JobScheduler.MaxSleep);
    }

    [Fact]
    public void AnOccurrenceDuringARunOfTheSameJob_IsQueuedOnce()
    {
        Apply(Job(JobA));
        var scheduler = Scheduler();
        scheduler.Tick(Start);
        scheduler.Tick(Start.AddMinutes(3));
        _runs.Started.Should().ContainSingle();

        // The run lasts: 10:10 and 10:15 fall while it goes on.
        scheduler.Tick(Start.AddMinutes(8));
        scheduler.Tick(Start.AddMinutes(13));

        scheduler.Pending.Should().Equal(JobA);
        _runs.End();
        scheduler.Tick(Start.AddMinutes(14));
        _runs.Started.Should().HaveCount(2, "one more run, not two");
        scheduler.Pending.Should().BeEmpty();
    }

    [Fact]
    public void JobsDueDuringARun_StartInTheirOrder_OneAtATime()
    {
        Apply(Job(JobA, "5 10 * * *"), Job(JobB, "6 10 * * *"));
        var scheduler = Scheduler();
        scheduler.Tick(Start);
        _runs.Busy = true;

        scheduler.Tick(Start.AddMinutes(3));
        scheduler.Tick(Start.AddMinutes(4));
        scheduler.Pending.Should().Equal(JobA, JobB);

        _runs.End();
        scheduler.Tick(Start.AddMinutes(5));
        _runs.Started.Should().Equal((JobA, RunTrigger.Scheduled));
        _runs.End();
        scheduler.Tick(Start.AddMinutes(6));
        _runs.Started.Should().Equal((JobA, RunTrigger.Scheduled), (JobB, RunTrigger.Scheduled));
    }

    [Fact]
    public void DisabledOnDemandOrRemovedJobs_AreNotScheduled_AndLeaveTheQueue()
    {
        Apply(Job(JobA), Job(JobB, enabled: false));
        var scheduler = Scheduler();
        scheduler.Tick(Start);
        _runs.Busy = true;
        scheduler.Tick(Start.AddMinutes(3));
        scheduler.Pending.Should().Equal(JobA);

        Apply(Job(JobA, cron: ""), Job(JobB, enabled: false));
        scheduler.Tick(Start.AddMinutes(4));

        scheduler.Pending.Should().BeEmpty();
        scheduler.NextOccurrence(JobA).Should().BeNull();
        scheduler.NextOccurrence(JobB).Should().BeNull();
        _history.Get(JobA).Should().NotBeNull("the job still exists, on demand");

        Apply();
        scheduler.Tick(Start.AddMinutes(5));
        _history.Get(JobA).Should().BeNull("a job removed from the schedule is forgotten");
    }

    [Fact]
    public void AScheduleResentUnchanged_KeepsTheNextOccurrence_AChangedCronDoesNot()
    {
        Apply(Job(JobA));
        var scheduler = Scheduler();
        scheduler.Tick(Start);

        Apply(Job(JobA));
        scheduler.Tick(Start.AddMinutes(3));
        _runs.Started.Should().ContainSingle("10:05 is still due after the same schedule came again");
        _runs.End();

        Apply(Job(JobA, "0 12 * * *"));
        scheduler.Tick(Start.AddMinutes(4));
        scheduler.NextOccurrence(JobA).Should().Be(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public void AJobWithAnUnknownTimeZone_IsNotScheduled_TheOthersAre()
    {
        Apply(Job(JobA, timeZone: "Mars/Olympus_Mons"), Job(JobB));
        var scheduler = Scheduler();

        scheduler.Tick(Start);

        scheduler.NextOccurrence(JobA).Should().BeNull();
        scheduler.NextOccurrence(JobB).Should().Be(Start.AddMinutes(3));
    }

    [Fact]
    public void CatchUp_RunsOnce_AJobThatMissedOccurrencesSinceItsLastSuccess()
    {
        Apply(Job(JobA, "0 3 * * *"), Job(JobB, "0 3 * * *"));
        _history.Track([JobA, JobB], Start.AddDays(-10));
        _history.RecordSuccess(JobA, Start.AddDays(-3), pruned: false);
        _history.RecordSuccess(JobB, Start.AddHours(-6), pruned: false);
        var scheduler = Scheduler();

        scheduler.CatchUp(Start);
        scheduler.Tick(Start);

        _runs.Started.Should().Equal((JobA, RunTrigger.Scheduled));
        scheduler.Pending.Should().BeEmpty("three missed days: one run");
    }

    [Fact]
    public void CatchUp_IgnoresAJobWithoutCatchUp_AndANewJob()
    {
        Apply(Job(JobA, "0 3 * * *", catchUp: false), Job(JobB, "0 3 * * *"));
        _history.Track([JobA], Start.AddDays(-10));
        var scheduler = Scheduler();

        scheduler.CatchUp(Start);
        scheduler.Tick(Start);

        _runs.Started.Should().BeEmpty("A does not catch up; B just reached the agent and missed nothing");
    }

    [Fact]
    public void CatchUp_WithoutASuccess_CountsFromWhenTheJobReachedTheAgent()
    {
        Apply(Job(JobA, "0 3 * * *"));
        _history.Track([JobA], Start.AddDays(-2));
        var scheduler = Scheduler();

        scheduler.CatchUp(Start);
        scheduler.Tick(Start);

        _runs.Started.Should().ContainSingle();
    }

    [Fact]
    public async Task TheService_CatchesUpAtStart_AndStartsAWaitingJobWhenTheRunInProgressEnds()
    {
        Apply(Job(JobA, "0 3 * * *"), Job(JobB, "0 3 * * *"));
        _history.Track([JobA, JobB], DateTimeOffset.UtcNow.AddDays(-3));
        using var scheduler = Scheduler();

        await scheduler.StartAsync(Ct);
        try
        {
            await WaitUntil(() => _runs.Started.Count == 1);
            scheduler.Pending.Should().Equal(JobB);

            _runs.End();
            await WaitUntil(() => _runs.Started.Count == 2);
            _runs.Started.Select(s => s.JobId).Should().Equal(JobA, JobB);
        }
        finally
        {
            await scheduler.StopAsync(Ct);
        }
    }

    [Fact]
    public async Task TheCurrentSecretsClient_FailsUnavailable_WithoutAStream_AndUsesTheStreamOpenNow()
    {
        var call = () => _secrets.GetAsync(JobA, Guid.NewGuid(), Ct);
        (await call.Should().ThrowAsync<Grpc.Core.RpcException>()).Which.StatusCode.Should().Be(Grpc.Core.StatusCode.Unavailable);

        var stream = new StreamSecrets();
        using (_secrets.Attach(stream))
        {
            (await _secrets.GetAsync(JobA, Guid.NewGuid(), Ct)).Should().BeSameAs(StreamSecrets.Response);
        }

        await call.Should().ThrowAsync<Grpc.Core.RpcException>("the stream ended");
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            DateTime.UtcNow.Should().BeBefore(deadline, "the condition should hold within 10 s");
            await Task.Delay(20, Ct);
        }
    }

    private sealed class StreamSecrets : IJobSecretsClient
    {
        public static readonly GetJobSecretsResponse Response = JobSecretsTests.Valid();

        public Task<GetJobSecretsResponse> GetAsync(Guid jobId, Guid runId, CancellationToken cancellationToken) => Task.FromResult(Response);
    }

    private sealed class FakeStarter : IRunStarter
    {
        private readonly ConcurrentQueue<(Guid JobId, RunTrigger Trigger)> _started = new();

        public event EventHandler? RunEnded;

        public volatile bool Busy;

        public IReadOnlyList<(Guid JobId, RunTrigger Trigger)> Started => [.. _started];

        public Guid? TryStart(Guid jobId, JobDefinition job, RunTrigger trigger, IJobSecretsClient secrets)
        {
            if (Busy)
            {
                return null;
            }

            Busy = true;
            _started.Enqueue((jobId, trigger));
            return Guid.NewGuid();
        }

        public void End()
        {
            Busy = false;
            RunEnded?.Invoke(this, EventArgs.Empty);
        }
    }
}
