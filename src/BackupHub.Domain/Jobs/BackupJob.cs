using BackupHub.Domain.Alerts;

namespace BackupHub.Domain.Jobs;

/// <summary>
/// What an agent backs up and where (DATA-MODEL.md). The agent and the destination are fixed at creation: another
/// target is another job, so a repository never changes under a job (decision 04b). The schedule and the retention
/// are flat columns (05a-1), so are the hooks (05b) and the Docker consistency mode (06c).
/// </summary>
public sealed class BackupJob
{
    private BackupJob()
    {
    }

    public Guid Id { get; private init; }

    public Guid TenantId { get; private init; }

    public Guid AgentId { get; private init; }

    public Guid DestinationId { get; private init; }

    public string Name { get; private set; } = string.Empty;

    public bool Enabled { get; private set; }

    /// <summary>The typed sources (PHASE-06): paths on the agent, within its roots.</summary>
    public IReadOnlyList<JobSource> Sources { get; private set; } = [];

    /// <summary>restic <c>--exclude</c> patterns.</summary>
    public IReadOnlyList<string> Excludes { get; private set; } = [];

    /// <summary>Upload limit with optional time windows (F12); null means unlimited.</summary>
    public BandwidthLimit? Bandwidth { get; private set; }

    /// <summary>5-field cron expression; null means the job runs only on demand.</summary>
    public string? Cron { get; private set; }

    /// <summary>IANA identifier in which <see cref="Cron"/> is read.</summary>
    public string TimeZone { get; private set; } = JobSchedule.DefaultTimeZone;

    /// <summary>Run once at the agent's start when a planned run was missed (PHASE-05).</summary>
    public bool CatchUp { get; private set; } = true;

    public int KeepLast { get; private set; }

    public int KeepDaily { get; private set; }

    public int KeepWeekly { get; private set; }

    public int KeepMonthly { get; private set; }

    public int KeepYearly { get; private set; }

    public PruneMode PruneMode { get; private set; }

    /// <summary>Name of a hook declared in the agent's <c>agent.json</c>, run before the backup; null for none.</summary>
    public string? PreHook { get; private set; }

    /// <summary>Name of a hook declared in the agent's <c>agent.json</c>, run after the run; null for none.</summary>
    public string? PostHook { get; private set; }

    public bool ContinueOnPreHookFailure { get; private set; }

    /// <summary>The Compose project stopped during the backup (F04); null: none.</summary>
    public string? ConsistencyProject { get; private set; }

    /// <summary>The longest stop of <see cref="ConsistencyProject"/>, in seconds; 0 when there is none.</summary>
    public int ConsistencyMaxStopSeconds { get; private set; }

    public DockerConsistency? DockerConsistency => DockerConsistency.Restore(ConsistencyProject, ConsistencyMaxStopSeconds);

    public bool AlertOnFailure { get; private set; } = true;

    public bool AlertOnSuccess { get; private set; }

    public bool AlertOnLate { get; private set; } = true;

    /// <summary>People who receive the job's alerts (F36).</summary>
    public IReadOnlyList<string> AlertRecipients { get; private set; } = [];

    /// <summary>Hours without success after which the job is late; null: a multiple of its period.</summary>
    public int? AlertLateAfterHours { get; private set; }

    /// <summary>When the late alert was sent; null while the job is not late. Cleared by the next success.</summary>
    public DateTimeOffset? LateNotifiedAt { get; private set; }

    public JobAlerts Alerts => JobAlerts.Restore(AlertOnFailure, AlertOnSuccess, AlertOnLate, AlertRecipients, AlertLateAfterHours);

    public JobHooks Hooks => JobHooks.Restore(PreHook, PostHook, ContinueOnPreHookFailure);

    /// <summary>The schedule, or null for a job run only on demand.</summary>
    public JobSchedule? Schedule => Cron is null ? null : JobSchedule.Restore(Cron, TimeZone, CatchUp);

    public RetentionPolicy Retention => RetentionPolicy.Restore(KeepLast, KeepDaily, KeepWeekly, KeepMonthly, KeepYearly, PruneMode);

    /// <summary>Incremented by each change: part of the schedule revision sent to the agent (<c>SyncSchedule</c>).</summary>
    /// <summary>07b (F23): the maintenance pass tests the restores of the job periodically (default: on). Not part of the agent's schedule.</summary>
    public bool RestoreTestEnabled { get; private set; } = true;

    /// <summary>Days between two successful restore tests (1 to 90, default 7).</summary>
    public int RestoreTestIntervalDays { get; private set; } = Maintenance.RestoreTestSettings.DefaultIntervalDays;

    /// <summary>Files restored by a test (1 to 100, default 10).</summary>
    public int RestoreTestSampleSize { get; private set; } = Maintenance.RestoreTestSettings.DefaultSampleSize;

    public Maintenance.RestoreTestSettings RestoreTest => new(RestoreTestEnabled, RestoreTestIntervalDays, RestoreTestSampleSize);

    /// <summary>Applies settings already validated; the schedule revision does not change (the server alone plans the tests).</summary>
    public void ConfigureRestoreTest(Maintenance.RestoreTestSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        RestoreTestEnabled = settings.Enabled;
        RestoreTestIntervalDays = settings.IntervalDays;
        RestoreTestSampleSize = settings.SampleSize;
    }

    public int Revision { get; private set; }

    public DateTimeOffset CreatedAt { get; private init; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public static BackupJob Create(Guid id, Guid agentId, Guid destinationId, JobSettings settings, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var job = new BackupJob
        {
            Id = id,
            AgentId = agentId,
            DestinationId = destinationId,
            CreatedAt = now.ToUniversalTime(),
        };
        job.Apply(settings, now);
        job.Revision = 1;
        return job;
    }

    public void Update(JobSettings settings, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(settings);
        Apply(settings, now);
        Revision++;
    }

    private void Apply(JobSettings settings, DateTimeOffset now)
    {
        Name = settings.Name;
        Enabled = settings.Enabled;
        Sources = settings.Sources;
        Excludes = settings.Excludes;
        Bandwidth = settings.Bandwidth;
        Cron = settings.Schedule?.Cron;
        TimeZone = settings.Schedule?.TimeZone ?? JobSchedule.DefaultTimeZone;
        CatchUp = settings.Schedule?.CatchUp ?? true;
        var retention = settings.Retention;
        KeepLast = retention.KeepLast;
        KeepDaily = retention.KeepDaily;
        KeepWeekly = retention.KeepWeekly;
        KeepMonthly = retention.KeepMonthly;
        KeepYearly = retention.KeepYearly;
        PruneMode = retention.Prune;
        PreHook = settings.Hooks.PreHook;
        PostHook = settings.Hooks.PostHook;
        ContinueOnPreHookFailure = settings.Hooks.ContinueOnPreHookFailure;
        ConsistencyProject = settings.DockerConsistency?.Project;
        ConsistencyMaxStopSeconds = settings.DockerConsistency?.MaxStopSeconds ?? 0;
        var alerts = settings.Alerts;
        AlertOnFailure = alerts.OnFailure;
        AlertOnSuccess = alerts.OnSuccess;
        AlertOnLate = alerts.OnLate;
        AlertRecipients = alerts.Recipients;
        AlertLateAfterHours = alerts.LateAfterHours;
        UpdatedAt = now.ToUniversalTime();
    }

    /// <summary>Records that the late alert was sent. False when it already was: the alert goes out once.</summary>
    public bool MarkLateNotified(DateTimeOffset now)
    {
        if (LateNotifiedAt is not null)
        {
            return false;
        }

        LateNotifiedAt = now.ToUniversalTime();
        return true;
    }

    /// <summary>A success ends the lateness. True when the job had been reported late (a recovery alert follows).</summary>
    public bool ClearLate()
    {
        if (LateNotifiedAt is null)
        {
            return false;
        }

        LateNotifiedAt = null;
        return true;
    }
}
