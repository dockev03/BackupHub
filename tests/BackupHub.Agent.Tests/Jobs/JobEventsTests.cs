using System.Collections.Concurrent;
using BackupHub.Agent.Jobs;
using BackupHub.Contracts.V1;
using Microsoft.Extensions.Logging.Abstractions;

namespace BackupHub.Agent.Tests.Jobs;

/// <summary>
/// Phase 04, sub-step 04c-2: the <c>JobEvent</c> messages. STARTED and the final event wait offline for the next
/// connection, in order; progress is only sent live, at most once per second, a newer one replacing a waiting one.
/// </summary>
public sealed class JobEventsTests : IDisposable
{
    private static readonly Guid RunId = Guid.Parse("0193c6a4-0000-7000-8000-000000000022");
    private static readonly Guid JobId = Guid.Parse("0193c6a4-0000-7000-8000-000000000011");
    private static readonly DateTimeOffset At = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private static readonly ResticStatus Status = new(0.5, 5, 10, 500, 1000, 0, 5, 5);

    private readonly JobEventOutbox _outbox = new(NullLogger<JobEventOutbox>.Instance);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _outbox.Dispose();

    private static JobEvent Started() => JobEvents.Started(RunId, JobId, RunTrigger.Manual, At);

    private static JobEvent Progress(double percent) =>
        JobEvents.Progress(RunId, JobId, RunTrigger.Manual, At, Status with { PercentDone = percent });

    private static JobEvent Cancelled() => JobEvents.Cancelled(RunId, JobId, RunTrigger.Manual, At);

    private static async Task EventuallyAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            DateTime.UtcNow.Should().BeBefore(deadline, "the condition should be met within 10 s");
            await Task.Delay(10, Ct);
        }
    }

    [Fact]
    public async Task Offline_StartedAndFinalWait_ProgressIsDropped_ThenAllIsSentInOrder()
    {
        _outbox.Publish(Started());
        _outbox.Publish(Progress(0.5));
        _outbox.Publish(Cancelled());

        _outbox.Pending.Select(e => e.Type).Should().Equal(JobEventType.Started, JobEventType.Cancelled);

        var sent = new ConcurrentQueue<AgentMessage>();
        using var connection = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var pump = _outbox.PumpAsync((m, _) => { sent.Enqueue(m); return Task.CompletedTask; }, connection.Token);
        await EventuallyAsync(() => sent.Count == 2);
        _outbox.Publish(Progress(0.7));
        await EventuallyAsync(() => sent.Count == 3);
        await connection.CancelAsync();
        await pump;

        sent.Select(m => m.JobEvent.Type).Should().Equal(JobEventType.Started, JobEventType.Cancelled, JobEventType.Progress);
        _outbox.Pending.Should().BeEmpty();
    }

    [Fact]
    public async Task ANewerProgress_ReplacesOneStillWaiting()
    {
        var gate = new TaskCompletionSource();
        var sent = new ConcurrentQueue<AgentMessage>();
        using var connection = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var pump = _outbox.PumpAsync(
            async (m, _) =>
            {
                sent.Enqueue(m);
                await gate.Task;
            },
            connection.Token);

        _outbox.Publish(Started());
        await EventuallyAsync(() => sent.Count == 1);
        _outbox.Publish(Progress(0.2));
        _outbox.Publish(Progress(0.4));
        _outbox.Pending.Select(e => e.Type).Should().Equal(JobEventType.Started, JobEventType.Progress);
        gate.SetResult();
        await EventuallyAsync(() => sent.Count == 2);
        await connection.CancelAsync();
        await pump;

        sent.Last().JobEvent.Progress.PercentDone.Should().Be(0.4);
    }

    [Fact]
    public async Task AFailedWrite_KeepsTheEventForTheNextConnection_AndDropsWaitingProgress()
    {
        var connected = new TaskCompletionSource();
        var pump = _outbox.PumpAsync(
            async (_, _) =>
            {
                await connected.Task;
                throw new IOException("Stream broken.");
            },
            Ct);
        _outbox.Publish(Started());
        _outbox.Publish(Progress(0.5));
        connected.SetResult();

        await pump.Invoking(p => p).Should().ThrowAsync<IOException>();

        _outbox.Pending.Select(e => e.Type).Should().Equal(JobEventType.Started);
    }

    [Fact]
    public void Offline_TheOldestEventIsDropped_BeyondTheLimit()
    {
        for (var i = 0; i <= JobEventOutbox.MaxPending; i++)
        {
            _outbox.Publish(JobEvents.Failed(RunId, JobId, RunTrigger.Manual, At, $"run {i}"));
        }

        _outbox.Pending.Should().HaveCount(JobEventOutbox.MaxPending);
        _outbox.Pending[0].ErrorMessage.Should().Be("run 1");
    }

    [Fact]
    public void Throttle_LetsOneProgressThroughPerSecond()
    {
        var time = new ManualTimeProvider();
        var throttle = new ProgressThrottle(time);

        throttle.TryPass().Should().BeTrue();
        time.Advance(TimeSpan.FromMilliseconds(999));
        throttle.TryPass().Should().BeFalse();
        time.Advance(TimeSpan.FromMilliseconds(1));
        throttle.TryPass().Should().BeTrue();
        throttle.TryPass().Should().BeFalse();
    }

    [Fact]
    public void Succeeded_WithUnreadableFiles_CarriesTheWarning()
    {
        var summary = new ResticSummary("abc", 1, 2, 3, 4, 6, 7, 0.25);
        var outcome = new BackupOutcome(true, null, summary, "Snapshot created, but 2 file(s) could not be read.", true, 2, true);

        var succeeded = JobEvents.Finished(RunId, JobId, RunTrigger.Manual, At, outcome);

        succeeded.Type.Should().Be(JobEventType.Succeeded);
        succeeded.TimestampUnixMs.Should().Be(At.ToUnixTimeMilliseconds());
        succeeded.Summary.Should().Be(new RunSummary
        {
            SnapshotId = "abc",
            FilesNew = 1,
            FilesChanged = 2,
            FilesUnmodified = 3,
            DataAddedBytes = 4,
            TotalFilesProcessed = 6,
            TotalBytesProcessed = 7,
            DurationMs = 250,
            Incomplete = true,
            UnreadableFiles = 2,
            RepositoryInitialized = true,
        });
        succeeded.ErrorMessage.Should().Contain("could not be read");
    }

    [Fact]
    public void AFailedOutcome_GivesFailed_WithItsMessage_AndNoSummary()
    {
        var failed = JobEvents.Finished(RunId, JobId, RunTrigger.Manual, At, new BackupOutcome(false, BackupFailure.Repository, null, "Wrong repository password."));

        failed.Type.Should().Be(JobEventType.Failed);
        failed.ErrorMessage.Should().Be("Wrong repository password.");
        failed.Summary.Should().BeNull();
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long _ticks = 1;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }
}
