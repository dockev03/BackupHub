using BackupHub.Application.Jobs;
using BackupHub.Infrastructure.Jobs;

namespace BackupHub.Server.IntegrationTests;

/// <summary>Phase 04, sub-step 04e: the run events reach only the subscribers of their tenant (S19).</summary>
public sealed class RunLiveEventHubTests
{
    private static RunLiveEvent Event(Guid tenantId, RunLiveKind kind = RunLiveKind.Progress) =>
        new(tenantId, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), kind, null, DateTimeOffset.UtcNow, null);

    [Fact]
    public void Publish_ReachesOnlyTheSubscribersOfTheTenant()
    {
        var hub = new RunLiveEventHub();
        var mine = Guid.NewGuid();
        using var subscription = hub.Subscribe(mine);
        using var other = hub.Subscribe(Guid.NewGuid());

        var runEvent = Event(mine);
        hub.Publish(runEvent);

        subscription.Reader.TryRead(out var received).Should().BeTrue();
        received.Should().Be(runEvent);
        other.Reader.TryRead(out _).Should().BeFalse();
    }

    [Fact]
    public void ASlowSubscriber_LosesItsOldestEvents_AndNeverBlocksThePublisher()
    {
        var hub = new RunLiveEventHub();
        var tenant = Guid.NewGuid();
        using var subscription = hub.Subscribe(tenant);

        for (var i = 0; i < RunLiveEventHub.SubscriberCapacity + 10; i++)
        {
            hub.Publish(Event(tenant));
        }

        var count = 0;
        while (subscription.Reader.TryRead(out _))
        {
            count++;
        }

        count.Should().Be(RunLiveEventHub.SubscriberCapacity);
    }

    [Fact]
    public void Dispose_UnsubscribesAndCompletesTheReader()
    {
        var hub = new RunLiveEventHub();
        var subscription = hub.Subscribe(Guid.NewGuid());
        hub.Count.Should().Be(1);

        subscription.Dispose();

        hub.Count.Should().Be(0);
        subscription.Reader.Completion.IsCompleted.Should().BeTrue();
    }

    [Fact]
    public void Subscribe_RefusesAnEmptyTenant() =>
        FluentActions.Invoking(() => new RunLiveEventHub().Subscribe(Guid.Empty)).Should().Throw<ArgumentException>();

    [Fact]
    public void Progress_FromAnAgent_IsClampedToSaneValues()
    {
        var progress = RunLiveProgress.From(double.NaN, -1, 5, -9, 10, -2, -3, -4);

        progress.PercentDone.Should().Be(0);
        progress.FilesDone.Should().Be(0);
        progress.BytesDone.Should().Be(0);
        progress.ErrorCount.Should().Be(0);
        progress.SecondsElapsed.Should().Be(0);
        progress.SecondsRemaining.Should().Be(0);
        RunLiveProgress.From(7, 1, 1, 1, 1, 0, 0, 0).PercentDone.Should().Be(1);
    }
}
