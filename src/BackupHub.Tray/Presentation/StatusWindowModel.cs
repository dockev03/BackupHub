using System.Globalization;
using BackupHub.Agent.Ipc;
using BackupHub.Tray.Resources;
using BackupHub.Tray.State;

namespace BackupHub.Tray.Presentation;

internal enum JobResult
{
    Succeeded,
    Failed,
    Cancelled,
    Never,
    Running,
}

internal sealed record StatusJobRow(Guid JobId, string Name, JobResult Result, string ResultText, string? NextText);

/// <param name="Percent">Null until restic reports a percentage.</param>
internal sealed record StatusRunning(string JobName, int? Percent, string Text);

/// <summary>What the status window shows, computed from what the agent said: no control, no colour, nothing to draw.</summary>
internal sealed record StatusWindowModel(
    TrayAssessment Assessment,
    string StateText,
    IReadOnlyList<StatusJobRow> Jobs,
    StatusRunning? Running,
    bool CanOpenConsole,
    string AgentVersionText,
    string? Notice)
{
    public static StatusWindowModel Build(TrayAssessment assessment, IpcStatus? status, string? notice, CultureInfo? culture = null)
    {
        var running = status?.Running;
        var jobs = (status?.Jobs ?? [])
            .Where(j => j.Enabled)
            .OrderBy(j => j.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(j => Row(j, running, culture))
            .ToList();

        StatusRunning? current = null;
        if (running is not null)
        {
            var name = status!.Jobs.FirstOrDefault(j => j.JobId == running.JobId)?.Name ?? string.Empty;
            int? percent = running.Percent is { } p ? Math.Clamp((int)Math.Round(p * 100), 0, 100) : null;
            current = new StatusRunning(name, percent, RunningText(percent, culture));
        }

        return new StatusWindowModel(
            assessment,
            TooltipFormatter.StateText(assessment, culture),
            jobs,
            current,
            ShellTargets.TryParseConsoleUrl(status?.ServerUrl) is not null,
            Strings.Format("About_Version", culture, status?.AgentVersion ?? "?"),
            notice);
    }

    private static StatusJobRow Row(IpcJobStatus job, IpcRunProgress? running, CultureInfo? culture)
    {
        var next = job.NextRun is { } due ? Strings.Format("Job_Next", culture, TooltipFormatter.Date(due, culture)) : null;
        if (running?.JobId == job.JobId)
        {
            int? percent = running.Percent is { } p ? Math.Clamp((int)Math.Round(p * 100), 0, 100) : null;
            return new StatusJobRow(job.JobId, job.Name, JobResult.Running, RunningText(percent, culture), next);
        }

        var when = job.LastFinished ?? job.LastSuccess;
        return job.LastOutcome switch
        {
            IpcRunOutcome.Succeeded => new StatusJobRow(job.JobId, job.Name, JobResult.Succeeded, Strings.Format("Job_Succeeded", culture, Date(when ?? job.LastSuccess, culture)), next),
            IpcRunOutcome.Failed => new StatusJobRow(job.JobId, job.Name, JobResult.Failed, Strings.Format("Job_Failed", culture, Date(when, culture)), next),
            IpcRunOutcome.Cancelled => new StatusJobRow(job.JobId, job.Name, JobResult.Cancelled, Strings.Format("Job_Cancelled", culture, Date(when, culture)), next),
            _ => job.LastSuccess is { } success
                ? new StatusJobRow(job.JobId, job.Name, JobResult.Succeeded, Strings.Format("Job_Succeeded", culture, Date(success, culture)), next)
                : new StatusJobRow(job.JobId, job.Name, JobResult.Never, Strings.Get("Job_Never", culture), next),
        };
    }

    private static string RunningText(int? percent, CultureInfo? culture) =>
        percent is { } value ? Strings.Format("Job_Running", culture, value) : Strings.Get("Job_RunningNoPercent", culture);

    private static string Date(DateTimeOffset? value, CultureInfo? culture) =>
        value is { } date ? TooltipFormatter.Date(date, culture) : "?";
}
