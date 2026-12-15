using BackupHub.Domain.Updates;

namespace BackupHub.Domain.Tests.Updates;

/// <summary>Sub-step 10b-3 (F41): waves, the decision of the engine and the end of a rollout.</summary>
public sealed class AgentUpdateRolloutTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 9, 0, 0, TimeSpan.Zero);

    private static AgentUpdateRollout Rollout(int waveSize = 2, bool pilot = true, bool halt = true) => AgentUpdateRollout.Create(
        Guid.CreateVersion7(),
        Guid.NewGuid(),
        AgentUpdatePackage.Create(
            Guid.CreateVersion7(), Guid.NewGuid(), new SignedPackageInfo("backuphub-agent", "1.2.0", "linux-x64"), 10, new string('a', 64),
            "untrusted comment: x\nRUQAAAAA\ntrusted comment: product=backuphub-agent version=1.2.0 rid=linux-x64\nAAAA\n", Guid.NewGuid(), Now),
        null,
        waveSize,
        pilot,
        halt,
        Guid.NewGuid(),
        Now);

    private static RolloutTargetView Waiting(int wave) => new(wave, RolloutTargetState.Waiting, null);

    private static RolloutTargetView Started(int wave, AgentUpdateStatus status) => new(wave, RolloutTargetState.Started, status);

    private static RolloutTargetView Skipped(int wave) => new(wave, RolloutTargetState.Skipped, null);

    [Theory]
    [InlineData(0, 3, true, new int[0])]
    [InlineData(1, 3, true, new[] { 0 })]
    [InlineData(2, 3, true, new[] { 0, 1 })]
    [InlineData(5, 2, true, new[] { 0, 1, 1, 2, 2 })]
    [InlineData(5, 2, false, new[] { 0, 0, 1, 1, 2 })]
    [InlineData(3, 1, false, new[] { 0, 1, 2 })]
    [InlineData(4, 50, true, new[] { 0, 1, 1, 1 })]
    public void AssignWaves_PutsAPilotAloneThenFillsTheWaves(int count, int waveSize, bool pilot, int[] expected) =>
        AgentUpdateRollout.AssignWaves(count, waveSize, pilot).Should().Equal(expected);

    [Theory]
    [InlineData(0)]
    [InlineData(51)]
    public void WaveSize_IsBounded(int waveSize)
    {
        AgentUpdateRollout.TryValidateWaveSize(waveSize).Should().BeFalse();
        var act = () => AgentUpdateRollout.AssignWaves(3, waveSize, true);
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void Decide_SendsTheFirstWaveThenWaitsForItsUpdatesToEnd()
    {
        AgentUpdateRollout.Decide(true, [Waiting(0), Waiting(1), Waiting(1)]).Should().Be(new RolloutStep(RolloutStepKind.DispatchWave, 0));
        AgentUpdateRollout.Decide(true, [Started(0, AgentUpdateStatus.Installing), Waiting(1)]).Should().Be(new RolloutStep(RolloutStepKind.Wait));
        AgentUpdateRollout.Decide(true, [Started(0, AgentUpdateStatus.Succeeded), Waiting(1), Waiting(1)])
            .Should().Be(new RolloutStep(RolloutStepKind.DispatchWave, 1));
    }

    [Fact]
    public void Decide_FinishesTheWaveItWasSendingAfterARestart()
    {
        // Wave 0 was half sent when the server stopped: the rest is sent, nothing earlier is in progress.
        AgentUpdateRollout.Decide(true, [Started(0, AgentUpdateStatus.Pending), Waiting(0), Waiting(1)])
            .Should().Be(new RolloutStep(RolloutStepKind.DispatchWave, 0));
    }

    [Theory]
    [InlineData(AgentUpdateStatus.Failed)]
    [InlineData(AgentUpdateStatus.Rejected)]
    [InlineData(AgentUpdateStatus.RolledBack)]
    public void Decide_HaltsAtOnceOnAFailure_EvenWhileOthersAreInProgress(AgentUpdateStatus failure)
    {
        AgentUpdateRollout.Decide(true, [Started(0, failure), Started(0, AgentUpdateStatus.Installing), Waiting(1)])
            .Should().Be(new RolloutStep(RolloutStepKind.Halt));
    }

    [Fact]
    public void Decide_GoesOnAfterAFailureWhenNotAskedToHalt()
    {
        AgentUpdateRollout.Decide(false, [Started(0, AgentUpdateStatus.RolledBack), Waiting(1)])
            .Should().Be(new RolloutStep(RolloutStepKind.DispatchWave, 1));
    }

    [Fact]
    public void Decide_DoesNotCountSkippedTargetsAsFailures()
    {
        AgentUpdateRollout.Decide(true, [Skipped(0), Waiting(1)]).Should().Be(new RolloutStep(RolloutStepKind.DispatchWave, 1));
    }

    [Fact]
    public void Decide_CompletesOnceEveryUpdateEnded()
    {
        AgentUpdateRollout.Decide(true, [Started(0, AgentUpdateStatus.Succeeded), Skipped(1)]).Should().Be(new RolloutStep(RolloutStepKind.Complete));
        AgentUpdateRollout.Decide(true, []).Should().Be(new RolloutStep(RolloutStepKind.Complete));
        AgentUpdateRollout.Decide(true, [Started(0, AgentUpdateStatus.Succeeded), Started(1, AgentUpdateStatus.Downloading)])
            .Should().Be(new RolloutStep(RolloutStepKind.Wait));
    }

    [Fact]
    public void Rollout_EndsOnceAndNeverChangesAgain()
    {
        var rollout = Rollout();
        rollout.Status.Should().Be(AgentUpdateRolloutStatus.Running);

        rollout.Halt("update_failed", Now.AddMinutes(1)).Should().BeTrue();
        rollout.Cancel(Now.AddMinutes(2)).Should().BeFalse();
        rollout.Complete(Now.AddMinutes(3)).Should().BeFalse();

        rollout.Status.Should().Be(AgentUpdateRolloutStatus.Halted);
        rollout.Reason.Should().Be("update_failed");
        rollout.FinishedAt.Should().Be(Now.AddMinutes(1));
        rollout.IsFinished.Should().BeTrue();
    }

    [Fact]
    public void Cancel_RecordsTheReason()
    {
        var rollout = Rollout();
        rollout.Cancel(Now).Should().BeTrue();
        rollout.Status.Should().Be(AgentUpdateRolloutStatus.Cancelled);
        rollout.Reason.Should().Be("cancelled");
    }

    [Fact]
    public void Create_RefusesAWaveSizeOutOfBounds()
    {
        var act = () => Rollout(waveSize: 0);
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void Target_IsSkippedFromTheStartWhenGivenAReason_AndAStartedOneIsNeverTakenBack()
    {
        var rollout = Guid.NewGuid();
        AgentUpdateRolloutTarget.Create(rollout, Guid.NewGuid(), Guid.NewGuid(), 0, "package_wrong_platform").State.Should().Be(RolloutTargetState.Skipped);

        var target = AgentUpdateRolloutTarget.Create(rollout, Guid.NewGuid(), Guid.NewGuid(), 1);
        target.State.Should().Be(RolloutTargetState.Waiting);
        var update = Guid.NewGuid();
        target.Start(update);
        target.Skip("rollout_halted").Should().BeFalse();
        target.State.Should().Be(RolloutTargetState.Started);

        // An agent found offline when its update was asked: skipped, with the failed update kept as a trace.
        var offline = AgentUpdateRolloutTarget.Create(rollout, Guid.NewGuid(), Guid.NewGuid(), 1);
        offline.Skip("agent_offline", update).Should().BeTrue();
        offline.State.Should().Be(RolloutTargetState.Skipped);
        offline.UpdateId.Should().Be(update);
    }
}
