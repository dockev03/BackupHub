using System.Text.Json;
using System.Text.Json.Serialization;
using BackupHub.Agent.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace BackupHub.Agent.Jobs;

/// <summary>What the agent knows of a job's past runs, on its own clock.</summary>
/// <param name="FirstSeen">When the job first reached this agent: without a success, a missed run is counted from here.</param>
/// <param name="LastSuccess">End of the last successful backup (a snapshot was created).</param>
/// <param name="LastPrune">End of the last <c>restic forget --prune</c> that succeeded (weekly prune, PHASE-05).</param>
public sealed record JobHistory(DateTimeOffset FirstSeen, DateTimeOffset? LastSuccess = null, DateTimeOffset? LastPrune = null);

/// <summary>
/// The local history of the jobs (<c>job-state.json</c> in the data directory): the catch-up at start compares the
/// last local success with the schedule, the weekly prune with the last prune. It is the agent's own record, the server
/// is not asked: the agent may start without it (PHASE-05). Written atomically, owner-only. Unreadable: the agent
/// starts from an empty history (no catch-up, a prune at the next success).
/// </summary>
public sealed partial class JobLocalState
{
    public const string FileName = "job-state.json";

    private const int MaxFileBytes = 4 * 1024 * 1024;

    private readonly Lock _gate = new();
    private readonly string? _path;
    private readonly ILogger _logger;
    private readonly Dictionary<Guid, JobHistory> _jobs = [];

    /// <summary>In memory only (tests).</summary>
    public JobLocalState()
        : this(null, NullLogger<JobLocalState>.Instance)
    {
    }

    public JobLocalState(string? dataDirectory, ILogger<JobLocalState> logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        _path = dataDirectory is null ? null : Path.Combine(dataDirectory, FileName);
        Load();
    }

    public JobHistory? Get(Guid jobId)
    {
        lock (_gate)
        {
            return _jobs.GetValueOrDefault(jobId);
        }
    }

    /// <summary>Keeps the history of <paramref name="jobIds"/> only (a job removed from the schedule is forgotten) and starts the new ones at <paramref name="now"/>.</summary>
    public void Track(IEnumerable<Guid> jobIds, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(jobIds);
        var ids = jobIds.ToHashSet();
        lock (_gate)
        {
            var changed = false;
            foreach (var removed in _jobs.Keys.Where(id => !ids.Contains(id)).ToList())
            {
                _jobs.Remove(removed);
                changed = true;
            }

            foreach (var id in ids.Where(id => !_jobs.ContainsKey(id)))
            {
                _jobs[id] = new JobHistory(now);
                changed = true;
            }

            if (changed)
            {
                Save();
            }
        }
    }

    public void RecordSuccess(Guid jobId, DateTimeOffset at, bool pruned)
    {
        lock (_gate)
        {
            var history = _jobs.GetValueOrDefault(jobId) ?? new JobHistory(at);
            _jobs[jobId] = history with { LastSuccess = at, LastPrune = pruned ? at : history.LastPrune };
            Save();
        }
    }

    private void Load()
    {
        if (_path is null || !File.Exists(_path))
        {
            return;
        }

        try
        {
            if (new FileInfo(_path).Length > MaxFileBytes)
            {
                throw new InvalidDataException("The job history is too large.");
            }

            var stored = JsonSerializer.Deserialize(File.ReadAllBytes(_path), JobLocalStateJson.Default.StoredState);
            foreach (var (id, history) in stored?.Jobs ?? [])
            {
                _jobs[id] = history;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            _jobs.Clear();
            LogUnreadable(_logger, e);
        }
    }

    private void Save()
    {
        if (_path is null)
        {
            return;
        }

        try
        {
            SecureFiles.WriteAtomically(_path, JsonSerializer.SerializeToUtf8Bytes(new StoredState(new Dictionary<Guid, JobHistory>(_jobs)), JobLocalStateJson.Default.StoredState));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Kept in memory: at worst, a catch-up or a prune too many after a restart.
            LogStoreFailed(_logger, e);
        }
    }

    internal sealed record StoredState(Dictionary<Guid, JobHistory> Jobs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Local job history unreadable, starting from an empty one")]
    private static partial void LogUnreadable(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "The local job history could not be stored; it is kept in memory")]
    private static partial void LogStoreFailed(ILogger logger, Exception exception);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(JobLocalState.StoredState))]
internal sealed partial class JobLocalStateJson : JsonSerializerContext;
