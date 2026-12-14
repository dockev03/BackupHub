using System.Text.Json.Serialization;
using BackupHub.Application.Alerts;
using BackupHub.Domain.Alerts;
using BackupHub.Domain.Jobs;

namespace BackupHub.Application.Jobs;

/// <summary>A window of a job's upload limit as the API shows it: <c>Days</c> are <c>mon</c> to <c>sun</c>, <c>KiBPerSecond</c> null means unlimited.</summary>
public sealed record BandwidthWindowDto(string Start, string End, IReadOnlyList<string> Days, int? KiBPerSecond);

/// <summary>The upload limit of a job (F12): a default (null = unlimited) and windows read in <c>TimeZone</c>.</summary>
public sealed record BandwidthLimitDto(int? DefaultKiBPerSecond, string TimeZone, IReadOnlyList<BandwidthWindowDto> Windows);

/// <summary>
/// A typed source of a job as the API shows it: <c>path</c> with <c>Path</c> set, <c>database</c> with
/// <c>InstanceId</c> and <c>Databases</c> (empty: all of them), or <c>compose</c> with <c>Project</c> and
/// <c>IncludeEnvFiles</c>. The fields of the other types are null and not written.
/// </summary>
public sealed record JobSourceDto(
    string Type,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Path,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? InstanceId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Databases = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Project = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? IncludeEnvFiles = null)
{
    public static JobSourceDto From(JobSource source) => source switch
    {
        PathSource path => new JobSourceDto(JobSource.PathType, path.Path),
        DatabaseSource database => new JobSourceDto(JobSource.DatabaseType, null, database.InstanceId, database.Databases),
        ComposeProjectSource compose => new JobSourceDto(JobSource.ComposeType, null, Project: compose.Project, IncludeEnvFiles: compose.IncludeEnvFiles),
        _ => throw new ArgumentOutOfRangeException(nameof(source), source.Type, "Unknown source type."),
    };
}

/// <summary>When a job runs on its own: a 5-field cron expression read in <c>TimeZone</c> (IANA), on the agent's clock.</summary>
public sealed record JobScheduleDto(string Cron, string TimeZone, bool CatchUp);

/// <summary>The snapshots a job keeps; all counts at 0 keep everything. <c>PruneMode</c> is <c>weekly</c> or <c>eachRun</c>.</summary>
public sealed record RetentionDto(int KeepLast, int KeepDaily, int KeepWeekly, int KeepMonthly, int KeepYearly, string PruneMode);

/// <summary>The hooks of a job: names of hooks declared in the agent's <c>agent.json</c>, null for none.</summary>
public sealed record JobHooksDto(string? PreHook, string? PostHook, bool ContinueOnPreHookFailure);

/// <summary>The Compose project a job stops while it backs up (F04), and the longest stop in seconds.</summary>
public sealed record DockerConsistencyDto(string Project, int MaxStopSeconds);

/// <summary>
/// A backup job as the API shows it. <c>Bandwidth</c> is null when the upload is not limited, <c>Schedule</c> when the job
/// runs only on demand. <c>NextRunAt</c> is the next planned run of an enabled scheduled job, worked out by the server
/// (the agent follows its own clock).
/// </summary>
public sealed record BackupJobDto(
    Guid Id,
    Guid AgentId,
    Guid DestinationId,
    string Name,
    bool Enabled,
    IReadOnlyList<JobSourceDto> Sources,
    IReadOnlyList<string> Excludes,
    BandwidthLimitDto? Bandwidth,
    JobScheduleDto? Schedule,
    RetentionDto Retention,
    JobHooksDto Hooks,
    JobAlertsDto Alerts,
    DateTimeOffset? NextRunAt,
    int Revision,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DockerConsistencyDto? DockerConsistency = null);

/// <summary>The editable fields of a job, as received; validated by the use case against the agent's platform and roots.</summary>
/// <param name="Schedule">Absent, or without cron expression: the job runs only on demand.</param>
/// <param name="Retention">Absent: every snapshot is kept.</param>
public sealed record JobInput(
    string? Name,
    bool Enabled,
    IReadOnlyList<JobSourceInput?>? Sources,
    IReadOnlyList<string?>? Excludes,
    BandwidthLimitInput? Bandwidth,
    JobScheduleInput? Schedule = null,
    RetentionInput? Retention = null,
    JobHooksInput? Hooks = null,
    JobAlertsInput? Alerts = null,
    DockerConsistencyInput? DockerConsistency = null);

public enum JobOutcome
{
    Done,
    NotFound,

    /// <summary>The fields are invalid: see <see cref="JobResult.Errors"/>.</summary>
    Invalid,

    /// <summary>Another job of the same agent already has this name (compared without case).</summary>
    DuplicateName,

    AgentNotFound,
    AgentRevoked,
    DestinationNotFound,

    /// <summary>The destination has no token: a job could not run.</summary>
    DestinationNotConnected,

    /// <summary>A source is not within the roots the agent declared (<see cref="JobResult.Errors"/> lists them).</summary>
    SourceOutsideRoots,

    /// <summary>A hook is not declared in the agent's <c>agent.json</c> (<see cref="JobResult.Errors"/> lists them under <c>hooks</c>).</summary>
    HookUnknown,

    /// <summary>A database source names no instance of the job's agent (<see cref="JobResult.Errors"/> lists them under <c>sources</c>).</summary>
    DatabaseInstanceUnknown,

    /// <summary>
    /// A Compose project (source or consistency mode) is not in the agent's last discovery with a folder, or its folder is
    /// outside the agent's roots (<see cref="JobResult.Errors"/> lists them under <c>projects</c>).
    /// </summary>
    ComposeProjectUnknown,
}

/// <summary>A repository created with a job: the only time its password is returned without a TOTP check.</summary>
public sealed record NewRepository(Guid Id, string Path, string Password)
{
    public sealed override string ToString() => $"NewRepository {{ Id = {Id}, Path = {Path}, Password = *** }}";
}

/// <param name="NewRepository">Set when this call created the repository of the agent on the destination.</param>
public sealed record JobResult(
    JobOutcome Outcome,
    BackupJobDto? Job = null,
    NewRepository? NewRepository = null,
    IReadOnlyDictionary<string, string[]>? Errors = null)
{
    public static JobResult Of(JobOutcome outcome) => new(outcome);
}

/// <summary>
/// Backup jobs of the tenant in scope (S19). Each change is followed by a <c>SyncSchedule</c> to the job's agent
/// (<see cref="IScheduleSync"/>).
/// </summary>
public interface IBackupJobs
{
    /// <summary>By name, optionally for one agent.</summary>
    Task<IReadOnlyList<BackupJobDto>> ListAsync(Guid? agentId, CancellationToken cancellationToken);

    Task<BackupJobDto?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>
    /// Creates a job, and the repository of the agent on the destination when it has none yet (then returned once with
    /// its password). With <paramref name="validateOnly"/>, runs every check and writes nothing: the result then has no job.
    /// </summary>
    Task<JobResult> CreateAsync(Guid agentId, Guid destinationId, JobInput input, Guid userId, CancellationToken cancellationToken, bool validateOnly = false);

    /// <summary>Changes the editable fields; the agent and the destination stay (decision 04b).</summary>
    Task<JobResult> UpdateAsync(Guid id, JobInput input, Guid userId, CancellationToken cancellationToken);

    /// <summary>Deletes the job; its repository and the backups in it stay.</summary>
    Task<JobOutcome> DeleteAsync(Guid id, Guid userId, CancellationToken cancellationToken);
}

/// <summary>A restic repository as the API shows it: never the password.</summary>
/// <param name="InitializedAt">When a run first created it with <c>restic init</c>; null until then.</param>
public sealed record RepositoryDto(Guid Id, Guid AgentId, Guid DestinationId, string Path, DateTimeOffset CreatedAt, DateTimeOffset? PasswordRevealedAt, DateTimeOffset? InitializedAt);

/// <summary>Repositories of the tenant in scope (S19).</summary>
public interface IRepositories
{
    /// <summary>By creation, optionally for one agent.</summary>
    Task<IReadOnlyList<RepositoryDto>> ListAsync(Guid? agentId, CancellationToken cancellationToken);

    Task<RepositoryDto?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>
    /// Decrypts the password, records the reveal and audits it. The caller has checked the user's second factor first
    /// (SECURITY.md S5).
    /// </summary>
    /// <returns>Null when the repository does not exist in the tenant.</returns>
    /// <exception cref="System.Security.Cryptography.CryptographicException">The Data Protection keys were lost.</exception>
    Task<string?> RevealPasswordAsync(Guid id, Guid userId, CancellationToken cancellationToken);
}

public enum JobSecretsOutcome
{
    Granted,

    /// <summary>No such job for this agent: unknown, another tenant's or another agent's, without telling which.</summary>
    Denied,

    /// <summary>The job exists but cannot run: destination without token, repository missing, keys lost.</summary>
    Unusable,
}

/// <summary>What restic needs to run a job, decrypted. Never returned by a REST API nor logged.</summary>
/// <param name="RcloneEnvironment"><c>RCLONE_CONFIG_&lt;NAME&gt;_*</c> variables of the destination's remote.</param>
/// <param name="Repository">The restic repository string, <c>rclone:&lt;remote&gt;:&lt;path&gt;</c>.</param>
/// <param name="DatabasePasswords">The stored passwords of the database instances the job's sources use, by instance id (06a-3).</param>
public sealed record JobSecrets(
    string ResticPassword,
    IReadOnlyDictionary<string, string> RcloneEnvironment,
    string Repository,
    IReadOnlyDictionary<Guid, string>? DatabasePasswords = null)
{
    public sealed override string ToString() => $"JobSecrets {{ Repository = {Repository}, *** }}";
}

public sealed record JobSecretsResult(JobSecretsOutcome Outcome, JobSecrets? Secrets = null, string? Reason = null);

/// <summary>
/// Secrets of a job for the agent that runs it (<c>GetJobSecrets</c>, S5): granted when the job belongs to the agent
/// named by the certificate, in the tenant in scope. Not tied to a pending request: scheduled runs (phase 05) start on
/// the agent alone.
/// </summary>
public interface IJobSecrets
{
    Task<JobSecretsResult> GetAsync(Guid agentId, Guid jobId, CancellationToken cancellationToken);
}

/// <summary>
/// Sends an agent the complete definition of its jobs (<c>SyncSchedule</c>, PROTOCOL.md) in the background: after each
/// change of one of its jobs, and when it connects with a revision other than the current one. Requests for the same
/// agent are merged and sent in order; an agent offline is synchronized at its next connection.
/// </summary>
public interface IScheduleSync
{
    /// <param name="knownRevision">The revision the agent announced in <c>Hello</c>: nothing is sent when it is current. Null always sends.</param>
    void Request(Guid tenantId, Guid agentId, string? knownRevision = null);
}
