using BackupHub.Contracts.V1;

namespace BackupHub.Agent.Jobs;

/// <summary>
/// The agent's copy of its jobs (<c>SyncSchedule</c>): the latest complete set sent by the server, replaced as a whole.
/// 05a-1 keeps it in memory and announces its revision in <c>Hello</c>, so a reconnection without change sends nothing;
/// 05a-2 stores it on disk and runs the scheduled jobs on the agent's clock. The paths, hooks and secrets are not
/// trusted from it: the executor checks the sources against the local roots (S2) and fetches secrets at run time (S5).
/// </summary>
public sealed class ScheduleState
{
    /// <summary>Far above any real agent: bounds what a faulty server can make the agent keep.</summary>
    public const int MaxJobs = 1000;

    private const int RevisionLength = 32;

    private readonly Lock _lock = new();
    private string _revision = string.Empty;
    private IReadOnlyList<JobDefinition> _jobs = [];

    /// <summary>Empty until the first schedule is received.</summary>
    public string Revision
    {
        get
        {
            lock (_lock)
            {
                return _revision;
            }
        }
    }

    public IReadOnlyList<JobDefinition> Jobs
    {
        get
        {
            lock (_lock)
            {
                return _jobs;
            }
        }
    }

    /// <summary>Replaces the schedule when it is well formed; otherwise keeps the current one.</summary>
    /// <param name="error">Why it was refused, without echoing what the server sent.</param>
    public bool TryApply(SyncSchedule schedule, out string error)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        error = string.Empty;
        if (schedule.Revision.Length != RevisionLength || !schedule.Revision.All(char.IsAsciiHexDigitLower))
        {
            error = "Invalid schedule revision.";
            return false;
        }

        if (schedule.Jobs.Count > MaxJobs)
        {
            error = "Too many jobs.";
            return false;
        }

        var ids = new HashSet<Guid>();
        foreach (var job in schedule.Jobs)
        {
            if (!Guid.TryParseExact(job.JobId, "D", out var id) || !ids.Add(id))
            {
                error = "Invalid or repeated job id.";
                return false;
            }
        }

        lock (_lock)
        {
            _revision = schedule.Revision;
            _jobs = [.. schedule.Jobs];
        }

        return true;
    }
}
