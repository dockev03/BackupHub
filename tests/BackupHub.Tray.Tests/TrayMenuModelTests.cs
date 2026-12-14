using System.Text.RegularExpressions;
using BackupHub.Agent.Ipc;
using BackupHub.Tray.Presentation;
using BackupHub.Tray.Resources;
using BackupHub.Tray.State;

namespace BackupHub.Tray.Tests;

public sealed partial class TrayMenuModelTests
{
    private static IReadOnlyList<MenuEntry> Build(IpcStatus? status, string? logPath = null, string? notice = null)
    {
        var assessment = TrayStateResolver.Resolve(status, TestData.Now);
        return TrayMenuModel.Build(new TrayMenuContext(assessment, status, logPath, notice, "Product"));
    }

    private static IEnumerable<MenuEntry> Flatten(IEnumerable<MenuEntry> entries) =>
        entries.SelectMany(e => new[] { e }.Concat(Flatten(e.Children ?? [])));

    [Fact]
    public void AtRest_OffersRunNowPerEnabledJob_SortedByName()
    {
        var status = TestData.Status([TestData.Job("Zeta"), TestData.Job("alpha"), TestData.Job("Off", enabled: false)]);

        var runNow = Build(status).Single(e => e.Id == TrayMenuIds.RunNow);

        runNow.Enabled.Should().BeTrue();
        runNow.Children!.Select(c => c.Text).Should().Equal("alpha", "Zeta");
        runNow.Children!.Should().OnlyContain(c => c.Enabled && c.Action == MenuAction.RunJob && c.JobId != null);
        Build(status).Should().NotContain(e => e.Id == TrayMenuIds.CancelRun);
    }

    [Fact]
    public void WhileRunning_OffersCancel_AndLocksTheRunEntries()
    {
        var running = new IpcRunProgress(Guid.NewGuid(), Guid.NewGuid(), TestData.Now, 0.2);

        var entries = Build(TestData.Status(running: running));

        entries.Single(e => e.Id == TrayMenuIds.CancelRun).Action.Should().Be(MenuAction.CancelRun);
        var runNow = entries.Single(e => e.Id == TrayMenuIds.RunNow);
        runNow.Enabled.Should().BeFalse();
        runNow.Children!.Should().OnlyContain(c => !c.Enabled);
    }

    [Fact]
    public void WhenTheServiceIsStopped_NothingCanBeStarted()
    {
        var entries = Build(null);

        entries.Single(e => e.Id == TrayMenuIds.RunNow).Enabled.Should().BeFalse();
        entries.Single(e => e.Id == TrayMenuIds.OpenConsole).Enabled.Should().BeFalse();
        entries.Single(e => e.Id == TrayMenuIds.Status).Text.Should().Be("Service arrêté");
    }

    [Fact]
    public void TheConsole_IsEnabledOnlyWithAUsableUrl()
    {
        Build(TestData.Status()).Single(e => e.Id == TrayMenuIds.OpenConsole).Enabled.Should().BeTrue();
        Build(TestData.Status(serverUrl: null)).Single(e => e.Id == TrayMenuIds.OpenConsole).Enabled.Should().BeFalse();
        Build(TestData.Status(serverUrl: "file:///c:/windows/system32/calc.exe")).Single(e => e.Id == TrayMenuIds.OpenConsole).Enabled.Should().BeFalse();
    }

    [Fact]
    public void TheLogs_AreOfferedOnlyWhenTheAgentGaveAFolder()
    {
        Build(TestData.Status()).Should().NotContain(e => e.Id == TrayMenuIds.OpenLogs);
        Build(TestData.Status(), @"C:\ProgramData\logs").Should().Contain(e => e.Id == TrayMenuIds.OpenLogs && e.Action == MenuAction.OpenLogs);
    }

    [Fact]
    public void ANotice_IsShownAsAnInertLine()
    {
        var notice = Build(TestData.Status(), notice: "Action réservée aux administrateurs").Single(e => e.Id == TrayMenuIds.Notice);

        notice.Enabled.Should().BeFalse();
        notice.Text.Should().Be("Action réservée aux administrateurs");
    }

    [Fact]
    public void About_ShowsTheProductAndTheAgentVersion_WithoutAWindow()
    {
        var about = Build(TestData.Status()).Single(e => e.Id == TrayMenuIds.About);

        about.Children!.Select(c => c.Text).Should().Equal("Product", "Version de l'agent 1.4.2");
        about.Children!.Should().OnlyContain(c => !c.Enabled);
    }

    [Fact]
    public void TheMenuIsClosed_NoQuitNoStopNoPauseOfTheServiceOrTheClient()
    {
        var running = new IpcRunProgress(Guid.NewGuid(), Guid.NewGuid(), TestData.Now, 0.5);
        var everything = new[]
        {
            Build(null),
            Build(TestData.Status(), @"C:\logs", "Action réservée aux administrateurs"),
            Build(TestData.Status(running: running), @"C:\logs"),
        }.SelectMany(Flatten).ToList();

        // Only these ids may exist (the per-job entries share a prefix).
        var allowed = new[]
        {
            TrayMenuIds.Status, TrayMenuIds.Notice, TrayMenuIds.Separator, TrayMenuIds.ShowStatus, TrayMenuIds.RunNow, TrayMenuIds.CancelRun,
            TrayMenuIds.OpenConsole, TrayMenuIds.OpenLogs, TrayMenuIds.About, TrayMenuIds.AboutProduct, TrayMenuIds.AboutVersion,
        };
        everything.Select(e => e.Id).Where(id => !id.StartsWith(TrayMenuIds.RunJobPrefix, StringComparison.Ordinal)).Should().OnlyContain(id => allowed.Contains(id));

        // The only way to "stop" anything is cancelling the backup in progress; never the service, never the tray.
        everything.Where(e => ForbiddenWords().IsMatch(e.Text)).Should().BeEmpty();
        everything.Where(e => StopWords().IsMatch(e.Text)).Should().OnlyContain(e => e.Action == MenuAction.CancelRun);
        everything.Select(e => e.Action).Distinct().Should().BeSubsetOf([MenuAction.None, MenuAction.ShowStatus, MenuAction.RunJob, MenuAction.CancelRun, MenuAction.OpenConsole, MenuAction.OpenLogs]);
    }

    [Fact]
    public void NoVisibleTextOfTheResources_OffersToQuitOrStopTheService()
    {
        // Guards the resource file itself, not only what the menu uses today.
        var offenders = Strings.Keys().Where(k => ForbiddenWords().IsMatch(Strings.Get(k))).ToList();

        offenders.Should().BeEmpty();
    }

    [GeneratedRegex(@"quit|exit|ferm|pause|désactiv|redémarr|arrêter le (service|client|agent)", RegexOptions.IgnoreCase)]
    private static partial Regex ForbiddenWords();

    [GeneratedRegex(@"arrêter|stop", RegexOptions.IgnoreCase)]
    private static partial Regex StopWords();
}
