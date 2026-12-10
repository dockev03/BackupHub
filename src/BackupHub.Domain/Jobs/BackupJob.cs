namespace BackupHub.Domain.Jobs;

/// <summary>
/// What an agent backs up and where (DATA-MODEL.md). The agent and the destination are fixed at creation: another
/// target is another job, so a repository never changes under a job (decision 04b). Scheduling, retention and hooks
/// come with phase 05.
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

    /// <summary>Absolute paths on the agent, within its roots.</summary>
    public IReadOnlyList<string> Sources { get; private set; } = [];

    /// <summary>restic <c>--exclude</c> patterns.</summary>
    public IReadOnlyList<string> Excludes { get; private set; } = [];

    /// <summary>Upload limit with optional time windows (F12); null means unlimited.</summary>
    public BandwidthLimit? Bandwidth { get; private set; }

    /// <summary>Incremented by each change: tells the agent its copy of the job is stale (phase 05).</summary>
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
        UpdatedAt = now.ToUniversalTime();
    }
}
