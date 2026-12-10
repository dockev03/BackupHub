using System.Collections.Concurrent;
using BackupHub.Agent.Jobs;
using BackupHub.Contracts.V1;
using Microsoft.Extensions.Logging.Abstractions;

namespace BackupHub.Agent.Tests.Jobs;

/// <summary>
/// Phase 05, sub-step 05a-3: the <c>JobEvent</c> messages not sent yet survive an agent restart (<c>job-events.bin</c>),
/// are sent in order, once written leave the file, and those written just before a stream failure go again (the server
/// records them idempotently).
/// </summary>
public sealed class JobEventOutboxTests : IDisposable
{
    private static readonly Guid JobId = Guid.Parse("0193c6a4-0000-7000-8000-000000000011");
    private static readonly DateTimeOffset At = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private static readonly ResticStatus Status = new(0.5, 5, 10, 500, 1000, 0, 5, 5);

    private readonly string _directory = Directory.CreateTempSubdirectory("bh-events-").FullName;
    private readonly ManualTimeProvider _time = new();

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private JobEventOutbox Outbox() => new(new JobEventStore(_directory), _time, NullLogger<JobEventOutbox>.Instance);

    private string StoreFile => Path.Combine(_directory, JobEventStore.FileName);

    private static JobEvent Started(Guid runId) => JobEvents.Started(runId, JobId, RunTrigger.Scheduled, At);

    private static JobEvent Failed(Guid runId, string message) => JobEvents.Failed(runId, JobId, RunTrigger.Scheduled, At, message);

    private static async Task EventuallyAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            DateTime.UtcNow.Should().BeBefore(deadline, "the condition should be met within 10 s");
            await Task.Delay(10, Ct);
        }
    }

    /// <summary>Runs a pump that records what it writes until <paramref name="count"/> events are written, then stops it.</summary>
    private static async Task<List<JobEvent>> SendAsync(JobEventOutbox outbox, int count)
    {
        var sent = new ConcurrentQueue<JobEvent>();
        using var connection = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var pump = outbox.PumpAsync((m, _) => { sent.Enqueue(m.JobEvent); return Task.CompletedTask; }, connection.Token);
        await EventuallyAsync(() => sent.Count >= count);
        await connection.CancelAsync();
        await pump;
        return [.. sent];
    }

    [Fact]
    public async Task EventsPublishedOffline_SurviveARestart_AndAreSentInOrder()
    {
        var first = Guid.CreateVersion7();
        var second = Guid.CreateVersion7();
        using (var outbox = Outbox())
        {
            outbox.Publish(Started(first));
            outbox.Publish(JobEvents.Progress(first, JobId, RunTrigger.Scheduled, At, Status));
            outbox.Publish(Failed(first, "one"));
            outbox.Publish(Started(second));
        }

        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(StoreFile).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        using var restarted = Outbox();
        restarted.Pending.Select(e => (e.RunId, e.Type)).Should().Equal(
            (first.ToString(), JobEventType.Started), (first.ToString(), JobEventType.Failed), (second.ToString(), JobEventType.Started));

        var sent = await SendAsync(restarted, 3);
        sent.Select(e => e.Type).Should().Equal(JobEventType.Started, JobEventType.Failed, JobEventType.Started);
        restarted.Pending.Should().BeEmpty();
        File.Exists(StoreFile).Should().BeFalse("everything was sent: the file goes");
    }

    [Fact]
    public async Task SentEvents_AreNotSentAgain_AfterARestart()
    {
        using (var outbox = Outbox())
        {
            outbox.Publish(Started(Guid.CreateVersion7()));
            await SendAsync(outbox, 1);
        }

        using var restarted = Outbox();
        restarted.Pending.Should().BeEmpty();
    }

    [Fact]
    public async Task ProgressEvents_AreNeverStored()
    {
        var runId = Guid.CreateVersion7();
        using (var outbox = Outbox())
        {
            var sent = new ConcurrentQueue<JobEvent>();
            using var connection = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            // Writes block: the progress waits in memory, connected.
            var gate = new TaskCompletionSource();
            var pump = outbox.PumpAsync(async (m, c) => { await gate.Task.WaitAsync(c); sent.Enqueue(m.JobEvent); }, connection.Token);
            outbox.Publish(Started(runId));
            outbox.Publish(JobEvents.Progress(runId, JobId, RunTrigger.Scheduled, At, Status));
            await EventuallyAsync(() => outbox.Pending.Count == 2);
            await connection.CancelAsync();
            await pump;
        }

        using var restarted = Outbox();
        restarted.Pending.Select(e => e.Type).Should().Equal(JobEventType.Started);
    }

    [Fact]
    public async Task AfterAStreamFailure_EventsWrittenInTheLastFiveMinutes_GoAgain_BeforeTheWaitingOnes()
    {
        var old = Guid.CreateVersion7();
        var recent = Guid.CreateVersion7();
        var waiting = Guid.CreateVersion7();
        using var outbox = Outbox();
        outbox.Publish(Started(old));
        await SendAsync(outbox, 1);
        _time.Advance(TimeSpan.FromMinutes(6));
        outbox.Publish(Started(recent));
        outbox.Publish(Failed(recent, "x"));
        await SendAsync(outbox, 2);
        outbox.Publish(Started(waiting));

        outbox.RequeueRecent();

        outbox.Pending.Select(e => (e.RunId, e.Type)).Should().Equal(
            (recent.ToString(), JobEventType.Started), (recent.ToString(), JobEventType.Failed), (waiting.ToString(), JobEventType.Started));
        using var restarted = Outbox();
        restarted.Pending.Should().HaveCount(3, "the requeued events are stored again");

        outbox.RequeueRecent();
        outbox.Pending.Should().HaveCount(3, "an event goes again once per failure, not twice");
    }

    [Fact]
    public void Offline_BeyondTheLimit_TheOldestStoredEventIsDropped()
    {
        using (var outbox = Outbox())
        {
            for (var i = 0; i <= JobEventOutbox.MaxPending; i++)
            {
                outbox.Publish(Failed(Guid.CreateVersion7(), $"run {i}"));
            }
        }

        using var restarted = Outbox();
        restarted.Pending.Should().HaveCount(JobEventOutbox.MaxPending);
        restarted.Pending[0].ErrorMessage.Should().Be("run 1");
    }

    [Fact]
    public void ARecordCutByACrash_EndsTheFile_TheEventsBeforeItAreKept_AndTheNextAppendIsReadable()
    {
        var kept = Guid.CreateVersion7();
        using (var outbox = Outbox())
        {
            outbox.Publish(Started(kept));
        }

        // A crash in the middle of the next append: a length, part of a record.
        File.AppendAllBytes(StoreFile, [40, 0, 0, 0, 0x0A, 0x24]);

        var next = Guid.CreateVersion7();
        using (var restarted = Outbox())
        {
            restarted.Pending.Select(e => e.RunId).Should().Equal(kept.ToString());
            restarted.Publish(Started(next));
        }

        using var again = Outbox();
        again.Pending.Select(e => e.RunId).Should().Equal(kept.ToString(), next.ToString());
    }

    [Theory]
    [InlineData(new byte[] { 1, 2, 3 })]
    [InlineData(new byte[] { 0x42, 0x48, 0x45, 0x56, 1, 0, 0, 0, 0 })]
    [InlineData(new byte[] { 0x42, 0x48, 0x45, 0x56, 1, 2, 0, 0, 0, 0xFF, 0xFF })]
    public void AnUnreadableFile_IsIgnored(byte[] content)
    {
        File.WriteAllBytes(StoreFile, content);

        using var outbox = Outbox();

        outbox.Pending.Should().BeEmpty();
        outbox.Publish(Started(Guid.CreateVersion7()));
        using var restarted = Outbox();
        restarted.Pending.Should().HaveCount(1, "the next event replaces the unreadable file");
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long _ticks = 1;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }
}
