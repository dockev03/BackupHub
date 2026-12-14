using BackupHub.Agent.Ipc;
using BackupHub.Tray.State;

namespace BackupHub.Tray.Tests;

public sealed class TrayStateResolverTests
{
    private static readonly DateTimeOffset Now = TestData.Now;

    [Fact]
    public void NoAnswer_IsStopped() =>
        TrayStateResolver.Resolve(null, Now).State.Should().Be(TrayState.Stopped);

    [Fact]
    public void ConnectedAndSucceeded_IsOk() =>
        TrayStateResolver.Resolve(TestData.Status(), Now).Should().Be(new TrayAssessment(TrayState.Ok));

    [Fact]
    public void ARunInProgress_IsRunning()
    {
        var running = new IpcRunProgress(Guid.NewGuid(), Guid.NewGuid(), Now, 0.4);
        TrayStateResolver.Resolve(TestData.Status(running: running), Now).State.Should().Be(TrayState.Running);
    }

    [Fact]
    public void ALastFailure_IsFailed()
    {
        var status = TestData.Status([TestData.Job(outcome: IpcRunOutcome.Failed)]);
        TrayStateResolver.Resolve(status, Now).State.Should().Be(TrayState.Failed);
    }

    [Fact]
    public void ADisabledJobThatFailed_IsIgnored()
    {
        var status = TestData.Status([TestData.Job(enabled: false, outcome: IpcRunOutcome.Failed), TestData.Job(outcome: IpcRunOutcome.Succeeded)]);
        TrayStateResolver.Resolve(status, Now).State.Should().Be(TrayState.Ok);
    }

    [Fact]
    public void ACancelledRun_IsNotAFailure()
    {
        var status = TestData.Status([TestData.Job(outcome: IpcRunOutcome.Cancelled)]);
        TrayStateResolver.Resolve(status, Now).State.Should().Be(TrayState.Ok);
    }

    [Fact]
    public void ServerUnreachable_IsAWarning()
    {
        var status = TestData.Status(connection: IpcConnectionState.Disconnected);
        TrayStateResolver.Resolve(status, Now).Should().Be(new TrayAssessment(TrayState.Warning, WarningReason.ServerUnreachable));
    }

    [Fact]
    public void ABackupLateByMoreThanTheTolerance_IsAWarning()
    {
        var status = TestData.Status([TestData.Job(outcome: IpcRunOutcome.Succeeded, nextRun: Now - TrayStateResolver.LateTolerance - TimeSpan.FromMinutes(1))]);
        TrayStateResolver.Resolve(status, Now).Should().Be(new TrayAssessment(TrayState.Warning, WarningReason.Late));
    }

    [Fact]
    public void ABackupJustDue_IsNotLate()
    {
        var status = TestData.Status([TestData.Job(outcome: IpcRunOutcome.Succeeded, nextRun: Now - TimeSpan.FromMinutes(2))]);
        TrayStateResolver.Resolve(status, Now).State.Should().Be(TrayState.Ok);
    }

    [Fact]
    public void Priority_RunningBeatsFailureAndWarning()
    {
        var running = new IpcRunProgress(Guid.NewGuid(), Guid.NewGuid(), Now, null);
        var status = TestData.Status([TestData.Job(outcome: IpcRunOutcome.Failed)], IpcConnectionState.Disconnected, running);
        TrayStateResolver.Resolve(status, Now).State.Should().Be(TrayState.Running);
    }

    [Fact]
    public void Priority_FailureBeatsWarning()
    {
        var status = TestData.Status([TestData.Job(outcome: IpcRunOutcome.Failed)], IpcConnectionState.Disconnected);
        TrayStateResolver.Resolve(status, Now).State.Should().Be(TrayState.Failed);
    }
}
