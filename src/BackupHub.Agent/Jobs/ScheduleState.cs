using BackupHub.Contracts.V1;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace BackupHub.Agent.Jobs;

/// <summary>
/// The agent's copy of its jobs (<c>SyncSchedule</c>): the latest complete set sent by the server, replaced as a whole.
/// Its revision goes in <c>Hello</c>, so a reconnection without change sends nothing. Since 05a-2 it is stored on disk
/// (<see cref="ScheduleStore"/>) and read back at start, and <see cref="JobScheduler"/> runs it on the agent's clock.
/// The paths, hooks and secrets are not trusted from it: the executor checks the sources against the local roots (S2)
/// and fetches secrets at run time (S5).
/// </summary>
public sealed partial class ScheduleState
{
    /// <summary>Far above any real agent: bounds what a faulty server can make the agent keep.</summary>
    public const int MaxJobs = 1000;

    private const int RevisionLength = 32;

    private readonly Lock _lock = new();
    private string _revision = string.Empty;
    private IReadOnlyList<JobDefinition> _jobs = [];
    private readonly ScheduleStore? _store;
    private readonly ILogger _logger;

    /// <summary>In memory only (tests).</summary>
    public ScheduleState()
        : this(null, NullLogger<ScheduleState>.Instance)
    {
    }

    /// <summary>Starts from the stored schedule; an unreadable or malformed one is ignored (the server sends it again).</summary>
    public ScheduleState(ScheduleStore? store, ILogger<ScheduleState> logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _store = store;
        _logger = logger;
        if (store is null)
        {
            return;
        }

        try
        {
            if (store.Load() is { } stored)
            {
                if (Validate(stored) is { } error)
                {
                    LogStoredRefused(logger, error);
                }
                else
                {
                    _revision = stored.Revision;
                    _jobs = [.. stored.Jobs];
                    LogStoredLoaded(logger, _revision, _jobs.Count);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            LogStoredUnreadable(logger, e);
        }
    }

    /// <summary>Raised after a new schedule replaced the current one (outside the lock).</summary>
    public event EventHandler? Changed;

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

    /// <summary>Replaces the schedule when it is well formed, and stores it; otherwise keeps the current one.</summary>
    /// <param name="error">Why it was refused, without echoing what the server sent.</param>
    public bool TryApply(SyncSchedule schedule, out string error)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        if (Validate(schedule) is { } invalid)
        {
            error = invalid;
            return false;
        }

        error = string.Empty;
        lock (_lock)
        {
            // Stored first, under the lock: two schedules received at once end on disk in the order they are kept.
            try
            {
                _store?.Save(schedule);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Kept in memory and acknowledged: after a restart the agent announces the stored revision and the
                // server sends the current one again.
                LogStoreFailed(_logger, e);
            }

            _revision = schedule.Revision;
            _jobs = [.. schedule.Jobs];
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    private static string? Validate(SyncSchedule schedule)
    {
        if (schedule.Revision.Length != RevisionLength || !schedule.Revision.All(char.IsAsciiHexDigitLower))
        {
            return "Invalid schedule revision.";
        }

        if (schedule.Jobs.Count > MaxJobs)
        {
            return "Too many jobs.";
        }

        var ids = new HashSet<Guid>();
        foreach (var job in schedule.Jobs)
        {
            if (!Guid.TryParseExact(job.JobId, "D", out var id) || !ids.Add(id))
            {
                return "Invalid or repeated job id.";
            }
        }

        return null;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Stored schedule revision {Revision} loaded ({Jobs} jobs)")]
    private static partial void LogStoredLoaded(ILogger logger, string revision, int jobs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Stored schedule ignored: {Reason}")]
    private static partial void LogStoredRefused(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Stored schedule unreadable, ignored until the server sends it again")]
    private static partial void LogStoredUnreadable(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "The schedule could not be stored; it is kept in memory")]
    private static partial void LogStoreFailed(ILogger logger, Exception exception);
}
