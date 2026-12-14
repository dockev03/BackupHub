using System.Globalization;
using BackupHub.Agent.Ipc;
using BackupHub.Tray.Resources;
using BackupHub.Tray.State;

namespace BackupHub.Tray.Presentation;

/// <summary>State, last success, next backup. Windows cuts a tooltip at 127 characters: so do we, on purpose.</summary>
internal static class TooltipFormatter
{
    public const int MaxLength = 127;

    public static string StateText(TrayAssessment assessment, CultureInfo? culture = null) => Strings.Get(
        assessment.State switch
        {
            TrayState.Ok => "State_Ok",
            TrayState.Running => "State_Running",
            TrayState.Failed => "State_Failed",
            TrayState.Warning => assessment.Reason == WarningReason.Late ? "State_WarningLate" : "State_WarningServer",
            _ => "State_Stopped",
        },
        culture);

    public static string Format(string productName, TrayAssessment assessment, IpcStatus? status, CultureInfo? culture = null)
    {
        var state = StateText(assessment, culture);
        if (assessment.State == TrayState.Running && status?.Running?.Percent is { } percent)
        {
            state = Strings.Format("Tooltip_Progress", culture, state, Math.Clamp((int)Math.Round(percent * 100), 0, 100));
        }

        var lines = new List<string> { Strings.Format("Tooltip_Title", culture, productName, state) };
        if (status is not null)
        {
            var enabled = status.Jobs.Where(j => j.Enabled).ToList();
            var lastSuccess = enabled.Where(j => j.LastSuccess is not null).Select(j => j.LastSuccess!.Value).DefaultIfEmpty().Max();
            lines.Add(lastSuccess == default
                ? Strings.Get("Tooltip_NoSuccess", culture)
                : Strings.Format("Tooltip_LastSuccess", culture, Date(lastSuccess, culture)));
            var next = enabled.Where(j => j.NextRun is not null).Select(j => j.NextRun!.Value).DefaultIfEmpty().Min();
            if (next != default)
            {
                lines.Add(Strings.Format("Tooltip_Next", culture, Date(next, culture)));
            }
        }

        var text = string.Join('\n', lines);
        return text.Length <= MaxLength ? text : string.Concat(text.AsSpan(0, MaxLength - 1), "…");
    }

    internal static string Date(DateTimeOffset value, CultureInfo? culture) =>
        value.ToLocalTime().ToString(Strings.Get("Format_DateTime", culture), culture ?? CultureInfo.CurrentCulture);
}
