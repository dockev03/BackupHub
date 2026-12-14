using BackupHub.Agent.Ipc;
using BackupHub.Tray.Presentation;
using BackupHub.Tray.State;

namespace BackupHub.Tray.Tests;

public sealed class StatusWindowModelTests
{
    private static StatusWindowModel Build(IpcStatus? status, string? notice = null) =>
        StatusWindowModel.Build(TrayStateResolver.Resolve(status, TestData.Now), status, notice);

    [Fact]
    public void ListsTheEnabledJobsByName_WithLastResultAndNextRun()
    {
        var status = TestData.Status([
            TestData.Job("Photos", lastSuccess: TestData.Now.AddDays(-1), outcome: IpcRunOutcome.Succeeded, nextRun: TestData.Now.AddHours(9)),
            TestData.Job("Documents", lastSuccess: TestData.Now.AddHours(-20), outcome: IpcRunOutcome.Failed, nextRun: TestData.Now.AddHours(1)),
            TestData.Job("Inactif", enabled: false),
        ]);

        var model = Build(status);

        model.Jobs.Select(j => j.Name).Should().Equal("Documents", "Photos");
        model.Jobs[0].Result.Should().Be(JobResult.Failed);
        model.Jobs[0].ResultText.Should().StartWith("Échec : ");
        model.Jobs[0].NextText.Should().StartWith("Prochaine : ");
        model.Jobs[1].Result.Should().Be(JobResult.Succeeded);
        model.StateText.Should().Be("Dernière sauvegarde en échec");
    }

    [Fact]
    public void AJobNeverRun_SaysSo_AndHasNoNextRunWhenNoneIsPlanned()
    {
        var model = Build(TestData.Status([TestData.Job("Documents")]));

        model.Jobs.Should().ContainSingle();
        model.Jobs[0].Result.Should().Be(JobResult.Never);
        model.Jobs[0].ResultText.Should().Be("Pas encore exécutée");
        model.Jobs[0].NextText.Should().BeNull();
    }

    [Fact]
    public void WhileRunning_ShowsTheJobAndThePercentage_OnTheJobRowToo()
    {
        var id = Guid.NewGuid();
        var status = TestData.Status([TestData.Job("Documents", id: id), TestData.Job("Photos")], running: new IpcRunProgress(Guid.NewGuid(), id, TestData.Now, 0.456));

        var model = Build(status);

        model.Running.Should().NotBeNull();
        model.Running!.JobName.Should().Be("Documents");
        model.Running.Percent.Should().Be(46);
        model.Running.Text.Should().Be("En cours (46 %)");
        model.Jobs.Single(j => j.JobId == id).Result.Should().Be(JobResult.Running);
    }

    [Fact]
    public void AnUnknownPercentage_IsShownWithoutANumber()
    {
        var id = Guid.NewGuid();
        var model = Build(TestData.Status([TestData.Job("Documents", id: id)], running: new IpcRunProgress(Guid.NewGuid(), id, TestData.Now, null)));

        model.Running!.Percent.Should().BeNull();
        model.Running.Text.Should().Be("En cours");
    }

    [Fact]
    public void AStoppedService_HasNoJobs_NoRunning_AndNoConsole()
    {
        var model = Build(null);

        model.Jobs.Should().BeEmpty();
        model.Running.Should().BeNull();
        model.CanOpenConsole.Should().BeFalse();
        model.StateText.Should().Be("Service arrêté");
    }

    [Fact]
    public void TheConsole_IsOfferedOnlyForAHttpAddress_AndTheNoticeIsCarried()
    {
        Build(TestData.Status()).CanOpenConsole.Should().BeTrue();
        Build(TestData.Status(serverUrl: "file:///c:/windows/system32/calc.exe")).CanOpenConsole.Should().BeFalse();
        Build(TestData.Status(), "Action réservée aux administrateurs").Notice.Should().Be("Action réservée aux administrateurs");
    }

    [Fact]
    public void InEnglish_TheSameModelIsInEnglish()
    {
        var english = Localization.Localization.English;
        var status = TestData.Status([TestData.Job("Documents", lastSuccess: TestData.Now.AddHours(-3), outcome: IpcRunOutcome.Succeeded, nextRun: TestData.Now.AddHours(5))]);

        var model = StatusWindowModel.Build(TrayStateResolver.Resolve(status, TestData.Now), status, null, english);

        model.StateText.Should().Be("Everything is up to date");
        model.Jobs[0].ResultText.Should().StartWith("Succeeded: ");
        model.Jobs[0].NextText.Should().StartWith("Next: ");
        model.AgentVersionText.Should().Be("Agent version 1.4.2");
    }
}
