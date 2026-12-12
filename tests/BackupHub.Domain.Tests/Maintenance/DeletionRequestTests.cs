using BackupHub.Domain.Maintenance;

namespace BackupHub.Domain.Tests.Maintenance;

/// <summary>Sub-step 07b (F26, SECURITY.md S15): a deletion request waits for its grace period, cancellable, then goes once.</summary>
public sealed class DeletionRequestTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);
    private static readonly string A = new('a', 64);
    private static readonly string B = new('b', 64);

    private static DeletionRequest Scheduled() =>
        DeletionRequest.Schedule(Guid.CreateVersion7(), Guid.NewGuid(), Guid.NewGuid(), [A, B], 7, TimeSpan.FromHours(24), Guid.NewGuid(), Now);

    [Fact]
    public void ASelection_IsOneTo100DistinctFullIds()
    {
        DeletionRequest.IsValidSelection([A]).Should().BeTrue();
        DeletionRequest.IsValidSelection([]).Should().BeFalse();
        DeletionRequest.IsValidSelection([A, A]).Should().BeFalse();
        DeletionRequest.IsValidSelection(["0a1b2c3d"]).Should().BeFalse("a short id could match another snapshot");
        DeletionRequest.IsValidSelection(["latest"]).Should().BeFalse();
        DeletionRequest.IsValidSelection(Enumerable.Range(0, 101).Select(i => i.ToString("x64", System.Globalization.CultureInfo.InvariantCulture)).ToList()).Should().BeFalse();
    }

    [Fact]
    public void ARequest_WaitsForItsGracePeriod()
    {
        var request = Scheduled();

        request.Status.Should().Be(OperationStatus.Scheduled);
        request.EffectiveAt.Should().Be(Now.AddHours(24));
        request.IsDue(Now.AddHours(23)).Should().BeFalse();
        request.MarkSent(Now.AddHours(23)).Should().BeFalse();
        request.IsDue(Now.AddHours(24)).Should().BeTrue();
    }

    [Fact]
    public void ARequest_IsCancellableDuringItsGracePeriod_Only()
    {
        var cancelled = Scheduled();
        var sent = Scheduled();
        var user = Guid.NewGuid();

        cancelled.Cancel(user, Now.AddHours(1)).Should().BeTrue();
        sent.MarkSent(Now.AddHours(25)).Should().BeTrue();

        cancelled.Status.Should().Be(OperationStatus.Cancelled);
        cancelled.CancelledBy.Should().Be(user);
        cancelled.MarkSent(Now.AddHours(25)).Should().BeFalse("a cancelled deletion never goes");
        sent.Cancel(user, Now.AddHours(26)).Should().BeFalse("the agent may already be deleting");
        sent.Status.Should().Be(OperationStatus.Pending);
    }

    [Fact]
    public void ADeletionTheAgentCouldNotTake_WaitsForTheNextPass()
    {
        var request = Scheduled();
        request.MarkSent(Now.AddHours(25));

        request.Postpone().Should().BeTrue();

        request.Status.Should().Be(OperationStatus.Scheduled);
        request.IsDue(Now.AddHours(26)).Should().BeTrue();
    }

    [Fact]
    public void AnEventForAScheduledRequest_ChangesNothing()
    {
        var request = Scheduled();

        request.Seen(Now, Now).Should().BeFalse();
        request.Finish(OperationStatus.Succeeded, Now, null, null, Now).Should().BeFalse();
        request.Status.Should().Be(OperationStatus.Scheduled);
    }

    [Fact]
    public void ASentRequest_EndsOnce()
    {
        var request = Scheduled();
        request.MarkSent(Now.AddHours(24));

        request.Seen(Now.AddHours(24), Now.AddHours(24)).Should().BeTrue();
        request.Finish(OperationStatus.Succeeded, Now.AddHours(24).AddMinutes(2), 120_000, "Snapshots forgotten, but the prune failed.", Now.AddHours(24).AddMinutes(2)).Should().BeTrue();
        request.Finish(OperationStatus.Failed, Now.AddHours(25), null, null, Now.AddHours(25)).Should().BeFalse();

        request.Status.Should().Be(OperationStatus.Succeeded);
        request.Message.Should().Contain("prune");
    }

    [Fact]
    public void TheProtection_Defaults_To7DaysAnd24Hours_AndLoweringItIsAnUnlock()
    {
        var settings = ProtectionSettings.Create(Guid.NewGuid());

        settings.EffectiveMinimumRetentionDays.Should().Be(7);
        settings.EffectiveDeletionGraceHours.Should().Be(24);
        ProtectionSettings.Unlocks(6, null).Should().BeTrue();
        ProtectionSettings.Unlocks(null, 1).Should().BeTrue();
        ProtectionSettings.Unlocks(30, 48).Should().BeFalse();
        ProtectionSettings.Unlocks(null, null).Should().BeFalse();
    }

    [Theory]
    [InlineData(0, null, "minimumRetentionDays")]
    [InlineData(366, null, "minimumRetentionDays")]
    [InlineData(null, 0, "deletionGraceHours")]
    [InlineData(null, 721, "deletionGraceHours")]
    public void TheProtection_IsBounded(int? days, int? hours, string field)
    {
        ProtectionSettings.TryValidate(days, hours, out var errors).Should().BeFalse();

        errors.Should().ContainKey(field);
    }
}
