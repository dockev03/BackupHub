using System.Globalization;
using BackupHub.Agent.Ipc;
using BackupHub.Tray.Resources;

namespace BackupHub.Tray.Presentation;

internal enum ToastKind
{
    Failed,
    Recovered,
}

internal sealed record ToastRequest(ToastKind Kind, string Title, string Message);

/// <summary>
/// Decides when a toast is shown: a backup that fails, and a backup that succeeds after having failed. The first status
/// read only sets the baseline (opening a session must not replay old failures), a service that stops answering changes
/// nothing, and several jobs at once give one toast per kind, never a burst. The names come from the status of the agent;
/// the events carry no file name and no error text.
/// </summary>
internal sealed class ToastPolicy
{
    private readonly Dictionary<Guid, DateTimeOffset?> _lastFinished = [];
    private readonly HashSet<Guid> _failing = [];
    private bool _baselineKnown;

    public IReadOnlyList<ToastRequest> Evaluate(IpcStatus? status, CultureInfo? culture = null)
    {
        if (status is null)
        {
            return [];
        }

        var failed = new List<string>();
        var recovered = new List<string>();
        foreach (var job in status.Jobs.Where(j => j.Enabled).OrderBy(j => j.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            var known = _lastFinished.TryGetValue(job.JobId, out var previousFinished);
            _lastFinished[job.JobId] = job.LastFinished;
            switch (job.LastOutcome)
            {
                case IpcRunOutcome.Failed:
                    var isNew = !known || previousFinished != job.LastFinished || !_failing.Contains(job.JobId);
                    _failing.Add(job.JobId);
                    if (_baselineKnown && isNew)
                    {
                        failed.Add(job.Name);
                    }

                    break;
                case IpcRunOutcome.Succeeded:
                    if (_failing.Remove(job.JobId) && _baselineKnown)
                    {
                        recovered.Add(job.Name);
                    }

                    break;
                default:
                    break;
            }
        }

        _baselineKnown = true;
        var requests = new List<ToastRequest>(2);
        if (failed.Count > 0)
        {
            requests.Add(new ToastRequest(ToastKind.Failed, Strings.Get("Toast_FailedTitle", culture), Message("Toast_FailedOne", "Toast_FailedMany", failed, culture)));
        }

        if (recovered.Count > 0)
        {
            requests.Add(new ToastRequest(ToastKind.Recovered, Strings.Get("Toast_RecoveredTitle", culture), Message("Toast_RecoveredOne", "Toast_RecoveredMany", recovered, culture)));
        }

        return requests;
    }

    private static string Message(string one, string many, List<string> names, CultureInfo? culture) =>
        names.Count == 1 ? Strings.Format(one, culture, names[0]) : Strings.Format(many, culture, names.Count);
}
