using BackupHub.Agent.Ipc;
using BackupHub.Tray.Presentation;

namespace BackupHub.Tray.Tests;

public sealed class ToastPolicyTests
{
    private static readonly Guid A = Guid.NewGuid();
    private static readonly Guid B = Guid.NewGuid();

    private static IpcStatus Status(params IpcJobStatus[] jobs) => TestData.Status(jobs);

    private static IpcJobStatus Job(Guid id, string name, IpcRunOutcome? outcome, int hoursAgo = 1) =>
        TestData.Job(name, lastSuccess: TestData.Now.AddHours(-hoursAgo - 10), outcome: outcome, id: id) with { LastFinished = TestData.Now.AddHours(-hoursAgo) };

    [Fact]
    public void TheFirstRead_OnlySetsTheBaseline_EvenWithAFailure()
    {
        var policy = new ToastPolicy();

        policy.Evaluate(Status(Job(A, "Documents", IpcRunOutcome.Failed))).Should().BeEmpty();
    }

    [Fact]
    public void ANewFailure_GivesOneToast_AndTheSameFailureDoesNotRepeat()
    {
        var policy = new ToastPolicy();
        policy.Evaluate(Status(Job(A, "Documents", IpcRunOutcome.Succeeded)));

        var toasts = policy.Evaluate(Status(Job(A, "Documents", IpcRunOutcome.Failed, 0)));

        toasts.Should().ContainSingle();
        toasts[0].Kind.Should().Be(ToastKind.Failed);
        toasts[0].Message.Should().Contain("Documents");
        policy.Evaluate(Status(Job(A, "Documents", IpcRunOutcome.Failed, 0))).Should().BeEmpty();
    }

    [Fact]
    public void ASecondFailureOfTheSameJob_IsANewEvent()
    {
        var policy = new ToastPolicy();
        policy.Evaluate(Status(Job(A, "Documents", IpcRunOutcome.Succeeded)));
        policy.Evaluate(Status(Job(A, "Documents", IpcRunOutcome.Failed, 3)));

        policy.Evaluate(Status(Job(A, "Documents", IpcRunOutcome.Failed, 0))).Should().ContainSingle(t => t.Kind == ToastKind.Failed);
    }

    [Fact]
    public void ASuccessAfterAFailure_GivesARecoveryToast_OnceOnly()
    {
        var policy = new ToastPolicy();
        policy.Evaluate(Status(Job(A, "Documents", IpcRunOutcome.Failed)));

        var toasts = policy.Evaluate(Status(Job(A, "Documents", IpcRunOutcome.Succeeded, 0)));

        toasts.Should().ContainSingle(t => t.Kind == ToastKind.Recovered);
        policy.Evaluate(Status(Job(A, "Documents", IpcRunOutcome.Succeeded, 0))).Should().BeEmpty();
    }

    [Fact]
    public void ASuccessWithoutAPreviousFailure_GivesNothing_AndACancellationNeither()
    {
        var policy = new ToastPolicy();
        policy.Evaluate(Status(Job(A, "Documents", IpcRunOutcome.Succeeded)));

        policy.Evaluate(Status(Job(A, "Documents", IpcRunOutcome.Succeeded, 0))).Should().BeEmpty();
        policy.Evaluate(Status(Job(A, "Documents", IpcRunOutcome.Cancelled, 0))).Should().BeEmpty();
    }

    [Fact]
    public void AStoppedService_ChangesNothing_AndKeepsTheBaseline()
    {
        var policy = new ToastPolicy();
        policy.Evaluate(Status(Job(A, "Documents", IpcRunOutcome.Failed)));

        policy.Evaluate(null).Should().BeEmpty();
        policy.Evaluate(Status(Job(A, "Documents", IpcRunOutcome.Failed))).Should().BeEmpty();
    }

    [Fact]
    public void SeveralJobsAtOnce_GiveOneToastPerKind_NeverABurst()
    {
        var policy = new ToastPolicy();
        policy.Evaluate(Status(Job(A, "Documents", IpcRunOutcome.Failed), Job(B, "Photos", IpcRunOutcome.Succeeded)));

        var toasts = policy.Evaluate(Status(Job(A, "Documents", IpcRunOutcome.Succeeded, 0), Job(B, "Photos", IpcRunOutcome.Failed, 0), Job(Guid.NewGuid(), "Base", IpcRunOutcome.Failed, 0)));

        toasts.Should().HaveCount(2);
        toasts.Select(t => t.Kind).Should().BeEquivalentTo([ToastKind.Failed, ToastKind.Recovered]);
        toasts.Single(t => t.Kind == ToastKind.Failed).Message.Should().Contain("2");
    }

    [Fact]
    public void ADisabledJob_NeverGivesAToast()
    {
        var policy = new ToastPolicy();
        policy.Evaluate(Status(Job(A, "Documents", IpcRunOutcome.Succeeded)));

        policy.Evaluate(Status(Job(A, "Documents", IpcRunOutcome.Failed, 0) with { Enabled = false })).Should().BeEmpty();
    }

    [Fact]
    public void TheTexts_NeverCarryAnythingButTheJobName()
    {
        var policy = new ToastPolicy();
        policy.Evaluate(Status(Job(A, "Documents", IpcRunOutcome.Succeeded)));

        var toast = policy.Evaluate(Status(Job(A, "Documents", IpcRunOutcome.Failed, 0)))[0];

        toast.Title.Should().Be("Sauvegarde en échec");
        toast.Message.Should().Be("« Documents » a échoué.");
    }
}
