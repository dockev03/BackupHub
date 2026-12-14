using System.Globalization;
using BackupHub.Agent.Ipc;
using BackupHub.Tray.Resources;
using BackupHub.Tray.State;

namespace BackupHub.Tray.Presentation;

/// <summary>What a menu entry does when clicked.</summary>
internal enum MenuAction
{
    None,
    ShowStatus,
    RunJob,
    CancelRun,
    OpenConsole,
    OpenLogs,
}

/// <summary>
/// The ids of the closed menu. There is deliberately no entry to quit the tray or to stop, pause or disable anything
/// of the agent: the "stop" below cancels the backup in progress only. A contract test pins this list.
/// </summary>
internal static class TrayMenuIds
{
    public const string Status = "status";
    public const string Notice = "notice";
    public const string Separator = "separator";
    public const string ShowStatus = "show-status";
    public const string RunNow = "run-now";
    public const string RunJobPrefix = "run-job:";
    public const string CancelRun = "cancel-run";
    public const string OpenConsole = "open-console";
    public const string OpenLogs = "open-logs";
    public const string About = "about";
    public const string AboutProduct = "about-product";
    public const string AboutVersion = "about-version";
}

internal sealed record MenuEntry(string Id, string Text, bool Enabled = true, MenuAction Action = MenuAction.None, Guid? JobId = null, IReadOnlyList<MenuEntry>? Children = null)
{
    public bool IsSeparator => Id == TrayMenuIds.Separator;
}

internal sealed record TrayMenuContext(TrayAssessment Assessment, IpcStatus? Status, string? LogPath, string? Notice, string ProductName);

internal static class TrayMenuModel
{
    private static readonly MenuEntry Separator = new(TrayMenuIds.Separator, string.Empty, false);

    public static IReadOnlyList<MenuEntry> Build(TrayMenuContext context, CultureInfo? culture = null)
    {
        var status = context.Status;
        var entries = new List<MenuEntry> { new(TrayMenuIds.Status, TooltipFormatter.StateText(context.Assessment, culture), false) };
        if (context.Notice is not null)
        {
            entries.Add(new MenuEntry(TrayMenuIds.Notice, context.Notice, false));
        }

        entries.Add(Separator);
        entries.Add(new MenuEntry(TrayMenuIds.ShowStatus, Strings.Get("Menu_ShowStatus", culture), true, MenuAction.ShowStatus));

        var running = status?.Running is not null;
        var jobs = (status?.Jobs ?? []).Where(j => j.Enabled).OrderBy(j => j.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        var children = jobs
            .Select(j => new MenuEntry(TrayMenuIds.RunJobPrefix + j.JobId.ToString("D"), j.Name, !running, MenuAction.RunJob, j.JobId))
            .ToList();
        entries.Add(new MenuEntry(TrayMenuIds.RunNow, Strings.Get("Menu_RunNow", culture), children.Count > 0 && !running, Children: children));
        if (running)
        {
            entries.Add(new MenuEntry(TrayMenuIds.CancelRun, Strings.Get("Menu_CancelRun", culture), true, MenuAction.CancelRun));
        }

        entries.Add(Separator);
        entries.Add(new MenuEntry(TrayMenuIds.OpenConsole, Strings.Get("Menu_OpenConsole", culture), ShellTargets.TryParseConsoleUrl(status?.ServerUrl) is not null, MenuAction.OpenConsole));
        if (!string.IsNullOrEmpty(context.LogPath))
        {
            entries.Add(new MenuEntry(TrayMenuIds.OpenLogs, Strings.Get("Menu_OpenLogs", culture), true, MenuAction.OpenLogs));
        }

        entries.Add(Separator);
        entries.Add(new MenuEntry(TrayMenuIds.About, Strings.Get("Menu_About", culture), true, Children:
        [
            new MenuEntry(TrayMenuIds.AboutProduct, Strings.Format("About_Product", culture, context.ProductName), false),
            new MenuEntry(TrayMenuIds.AboutVersion, Strings.Format("About_Version", culture, status?.AgentVersion ?? "?"), false),
        ]));
        return entries;
    }
}
