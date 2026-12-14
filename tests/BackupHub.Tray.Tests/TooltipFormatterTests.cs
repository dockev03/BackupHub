using BackupHub.Agent.Ipc;
using BackupHub.Tray.Presentation;
using BackupHub.Tray.State;

namespace BackupHub.Tray.Tests;

public sealed class TooltipFormatterTests
{
    private static readonly DateTimeOffset Now = TestData.Now;

    [Fact]
    public void ShowsStateLastSuccessAndNextRun()
    {
        var status = TestData.Status([
            TestData.Job("A", lastSuccess: Now.AddDays(-1), nextRun: Now.AddHours(5)),
            TestData.Job("B", lastSuccess: Now.AddHours(-3), nextRun: Now.AddHours(2)),
        ]);

        var text = TooltipFormatter.Format("Product", new TrayAssessment(TrayState.Ok), status);

        var lines = text.Split('\n');
        lines.Should().HaveCount(3);
        lines[0].Should().Be("Product : Tout est à jour");
        lines[1].Should().Contain(TooltipFormatter.Date(Now.AddHours(-3), null));
        lines[2].Should().Contain(TooltipFormatter.Date(Now.AddHours(2), null));
    }

    [Fact]
    public void WithoutAnySuccess_SaysSo()
    {
        var text = TooltipFormatter.Format("Product", new TrayAssessment(TrayState.Ok), TestData.Status([TestData.Job()]));

        text.Should().Contain("Aucune sauvegarde réussie").And.NotContain("Prochaine");
    }

    [Fact]
    public void WhileRunning_ShowsThePercentage()
    {
        var running = new IpcRunProgress(Guid.NewGuid(), Guid.NewGuid(), Now, 0.456);
        var status = TestData.Status(running: running);

        TooltipFormatter.Format("Product", new TrayAssessment(TrayState.Running), status).Should().StartWith("Product : Sauvegarde en cours (46 %)");
    }

    [Fact]
    public void WhenStopped_IsOneLine() =>
        TooltipFormatter.Format("Product", new TrayAssessment(TrayState.Stopped), null).Should().Be("Product : Service arrêté");

    [Theory]
    [InlineData(WarningReason.ServerUnreachable, "Serveur injoignable")]
    [InlineData(WarningReason.Late, "Sauvegarde en retard")]
    public void AWarning_NamesItsReason(WarningReason reason, string expected) =>
        TooltipFormatter.Format("Product", new TrayAssessment(TrayState.Warning, reason), TestData.Status()).Should().Contain(expected);

    [Fact]
    public void IsCutAtTheWindowsLimit()
    {
        var text = TooltipFormatter.Format(new string('P', 200), new TrayAssessment(TrayState.Ok), TestData.Status());

        text.Length.Should().BeLessThanOrEqualTo(TooltipFormatter.MaxLength);
        text.Should().EndWith("…");
    }
}
