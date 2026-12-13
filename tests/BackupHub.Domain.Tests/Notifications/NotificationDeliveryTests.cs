using BackupHub.Domain.Notifications;

namespace BackupHub.Domain.Tests.Notifications;

public sealed class NotificationDeliveryTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 13, 10, 0, 0, TimeSpan.Zero);

    private static readonly NotificationChannel Channel = NotificationChannel.CreateDefaultEmail(Guid.NewGuid(), "E-mail", Now);

    [Fact]
    public void WithoutGrouping_TheMessageIsDueAtOnce_AndTakesNothingElse()
    {
        var delivery = NotificationDelivery.Queue(Guid.NewGuid(), Channel, null, NotificationEvent.RunFailed, new NotificationModel { JobName = "A" }, [], 0, Now);

        delivery.NextAttemptAt.Should().Be(Now);
        delivery.TryJoin(new NotificationModel { JobName = "B" }, Now).Should().BeFalse();
        delivery.Items.Should().HaveCount(1);
    }

    [Fact]
    public void AGroupedMessage_GathersTheBurst_UntilItsWindowCloses()
    {
        var delivery = NotificationDelivery.Queue(Guid.NewGuid(), Channel, null, NotificationEvent.RunFailed, new NotificationModel { JobName = "A" }, [], 60, Now);

        delivery.NextAttemptAt.Should().Be(Now.AddSeconds(60));
        delivery.TryJoin(new NotificationModel { JobName = "B" }, Now.AddSeconds(30)).Should().BeTrue();
        delivery.TryJoin(new NotificationModel { JobName = "C" }, Now.AddSeconds(60)).Should().BeFalse();
        delivery.Items.Select(i => i.JobName).Should().Equal("A", "B");
    }

    [Fact]
    public void AGroupedMessage_IsBounded()
    {
        var delivery = NotificationDelivery.Queue(Guid.NewGuid(), Channel, null, NotificationEvent.RunFailed, new NotificationModel(), [], 600, Now);
        for (var i = 1; i < NotificationDelivery.MaxItems; i++)
        {
            delivery.TryJoin(new NotificationModel(), Now).Should().BeTrue();
        }

        delivery.TryJoin(new NotificationModel(), Now).Should().BeFalse();
        delivery.Items.Should().HaveCount(NotificationDelivery.MaxItems);
    }

    [Fact]
    public void AMessageTriedOnce_TakesNothingElse_AndGivesUpWithoutRetry()
    {
        var delivery = NotificationDelivery.Queue(Guid.NewGuid(), Channel, null, NotificationEvent.RunFailed, new NotificationModel(), [], 600, Now);

        delivery.MarkAttemptFailed("timeout", Now.AddMinutes(1));
        delivery.Status.Should().Be(DeliveryStatus.Pending);
        delivery.TryJoin(new NotificationModel(), Now).Should().BeFalse();

        delivery.MarkAttemptFailed(new string('x', 1000), null);
        delivery.Status.Should().Be(DeliveryStatus.Failed);
        delivery.Attempts.Should().Be(2);
        delivery.LastError.Should().HaveLength(NotificationDelivery.ErrorMaxLength);
    }

    [Fact]
    public void TheSubjectKeys_AreStable()
    {
        var id = Guid.Parse("0123456789abcdef0123456789abcdef");

        SubjectKeys.Job(id).Should().Be("job:0123456789abcdef0123456789abcdef");
        SubjectKeys.Agent(id).Should().StartWith("agent:");
    }
}
