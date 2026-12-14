using System.Threading.Channels;

using BackupHub.Application.Databases;
using BackupHub.Application.Jobs;
using BackupHub.Domain.Databases;

namespace BackupHub.Application.Agents;

/// <summary>
/// The requests the server may send on an agent's stream: a closed set (SECURITY.md S4). The agent validates each of
/// them itself; the server never widens what it accepts.
/// </summary>
public abstract record AgentRequest;

/// <summary>One level of a directory inside the agent's roots; an empty path asks for the roots themselves.</summary>
public sealed record ListDirectoryRequest(string Path, string PageToken) : AgentRequest
{
    /// <summary>Longest path the server forwards (PROTOCOL.md: 4,096 characters).</summary>
    public const int PathMaxLength = 4096;

    /// <summary>Longest page token the server forwards (PROTOCOL.md: 2,048 characters).</summary>
    public const int PageTokenMaxLength = 2048;

    /// <summary>The form the agent can accept at all: bounded, no NUL character. Path rules are the agent's (S4).</summary>
    public static bool IsWellFormed(string path, string pageToken) =>
        path.Length <= PathMaxLength
        && pageToken.Length <= PageTokenMaxLength
        && !path.Contains('\0', StringComparison.Ordinal)
        && !pageToken.Contains('\0', StringComparison.Ordinal);
}

/// <summary>
/// Run <c>rclone lsd</c> on a destination. Carries no secret (S5): while this request waits for its answer, the agent
/// may fetch the destination's configuration once with <c>GetDestinationSecrets</c> (<see cref="IAgentSecretGrants"/>).
/// </summary>
public sealed record TestDestinationRequest(Guid DestinationId) : AgentRequest;

/// <summary>
/// Start a backup of a job now (<c>RunJobNow</c>). Carries the job's definition, never a secret (S5): the agent fetches
/// them with <c>GetJobSecrets</c> and checks the sources against its own roots (S2). Answered by <c>RunAccepted</c>.
/// </summary>
/// <param name="Instances">The agent's database instances: a database source carries its instance's parameters (06a-3).</param>
public sealed record RunJobNowRequest(BackupJobDto Job, IReadOnlyList<DatabaseInstanceDto>? Instances = null) : AgentRequest
{
    /// <summary>07b (S15, F26): the tenant's minimum age of snapshots, kept by every retention.</summary>
    public int MinimumRetentionDays { get; init; } = Domain.Maintenance.ProtectionSettings.DefaultMinimumRetentionDays;
}

/// <summary>
/// The complete definition of the agent's jobs (<c>SyncSchedule</c>, PHASE-05): the agent keeps it and runs the
/// scheduled jobs on its own clock. Never a secret (S5). <c>Revision</c> names this set of jobs and of the agent's
/// database instances; answered by <c>Ack</c>.
/// </summary>
/// <param name="Instances">The agent's database instances, whose parameters go in the database sources (06a-3).</param>
public sealed record SyncScheduleRequest(string Revision, IReadOnlyList<BackupJobDto> Jobs, IReadOnlyList<DatabaseInstanceDto>? Instances = null) : AgentRequest
{
    /// <summary>07b (S15, F26): the tenant's minimum age of snapshots, kept by every retention.</summary>
    public int MinimumRetentionDays { get; init; } = Domain.Maintenance.ProtectionSettings.DefaultMinimumRetentionDays;
}

/// <summary>Stop the agent's running run (<c>CancelRun</c>); answered by <c>Ack</c>, then a <c>CANCELLED</c> event.</summary>
public sealed record CancelRunRequest(Guid RunId) : AgentRequest;

/// <summary>
/// Size of a job's repository and quota of its destination (<c>GetRepositoryStats</c>, F13). Only the job's id: the
/// agent fetches the secrets with <c>GetJobSecrets</c>, like a run. Answered by the figures.
/// </summary>
public sealed record GetRepositoryStatsRequest(Guid JobId) : AgentRequest;

/// <summary>
/// The running database containers and Compose projects of the agent (<c>DiscoverDocker</c>, F02). Refused by the
/// agent with <c>ERROR_DISABLED</c> unless its local configuration enables Docker (S10).
/// </summary>
public sealed record DiscoverDockerRequest : AgentRequest;

/// <summary>
/// Restore one database snapshot into an instance of the agent (<c>RestoreDatabase</c>, 06b, F22). Parameters only,
/// never a secret (S5, S9): the agent fetches them with <c>GetRestoreSecrets</c>. Answered by <c>RunAccepted</c> with
/// <see cref="RestoreId"/>, then by the events of the run slot.
/// </summary>
/// <param name="Target">The target instance, whose parameters go in the request.</param>
public sealed record RestoreDatabaseRequest(
    Guid RestoreId,
    Guid JobId,
    Guid SourceInstanceId,
    string Database,
    string Snapshot,
    DatabaseInstanceDto Target,
    string TargetDatabase,
    bool Overwrite) : AgentRequest;

/// <summary>
/// Restore files from a snapshot of a job (<c>RestoreFiles</c>, 07a-2, F21, F25) on the target agent, into a new
/// folder of its local <c>restoreDirectory</c>. Ids and paths of the snapshot only, never a target folder nor a secret
/// (S4, S5): the agent fetches the secrets with <c>GetRestoreSecrets</c>. Answered by <c>RunAccepted</c> with
/// <see cref="RestoreId"/>, then by the events of the run slot.
/// </summary>
public sealed record RestoreFilesRequest(Guid RestoreId, Guid JobId, string SnapshotId, IReadOnlyList<string> Paths) : AgentRequest;

/// <summary>An integrity check of a job's repository (<c>CheckRepository</c>, 07b, F20); answered by <c>RunAccepted</c> with this id.</summary>
public sealed record CheckRepositoryRequest(Guid CheckId, Guid JobId, int ReadDataPercent) : AgentRequest;

/// <summary>A restore test of a job (<c>VerifyRestore</c>, 07b, F23); answered by <c>RunAccepted</c> with this id.</summary>
public sealed record VerifyRestoreRequest(Guid TestId, Guid JobId, int SampleSize) : AgentRequest;

/// <summary>The deletion of snapshots of a job (<c>ForgetSnapshots</c>, 07b, F26); answered by <c>RunAccepted</c> with this id.</summary>
public sealed record ForgetSnapshotsRequest(Guid DeletionId, Guid JobId, IReadOnlyList<string> SnapshotIds, int MinimumAgeDays) : AgentRequest;

/// <summary>
/// Install a signed package on the agent (<c>UpdateAgent</c>, 10b-2, F41): no URL and no command, only what the agent
/// needs to download the package on its own channel and check it (S11). Answered by <c>Ack</c>, then by update events.
/// </summary>
public sealed record UpdateAgentRequest(Guid UpdateId, string Version, long SizeBytes, string Sha256, string Signature) : AgentRequest;

/// <summary>Which snapshots of a job <see cref="ListSnapshotsRequest"/> asks for (PROTOCOL.md, "Snapshots").</summary>
public enum SnapshotKindFilter
{
    /// <summary>Every snapshot of the job.</summary>
    All,

    /// <summary>The snapshots of the path sources: neither a database nor a Compose tag.</summary>
    Paths,

    /// <summary>The snapshots of one instance, or of one of its databases.</summary>
    Database,

    /// <summary>The snapshots of the Compose sources, or of one project.</summary>
    Compose,
}

/// <summary>
/// The snapshots of a job (<c>ListSnapshots</c>, 07a-1, F21). Only ids and names the agent checks again: it builds the
/// restic tags itself and fetches the secrets with <c>GetJobSecrets</c>.
/// </summary>
public sealed record ListSnapshotsRequest(
    Guid JobId,
    SnapshotKindFilter Kind = SnapshotKindFilter.All,
    Guid? InstanceId = null,
    string? Database = null,
    string? Project = null) : AgentRequest;

/// <summary>One level of a directory inside a snapshot of a job (<c>ListSnapshotDirectory</c>, 07a-1), metadata only (S4).</summary>
public sealed record ListSnapshotDirectoryRequest(Guid JobId, string SnapshotId, string Path, string PageToken) : AgentRequest;

/// <summary>The changes between two snapshots of a job (<c>DiffSnapshots</c>, 07a-1, F24): paths and figures only.</summary>
public sealed record DiffSnapshotsRequest(Guid JobId, string FromSnapshotId, string ToSnapshotId) : AgentRequest;

/// <summary>Forms of the snapshot requests the server checks before sending; the agent checks everything again.</summary>
public static partial class SnapshotRequests
{
    /// <summary>Longest path inside a snapshot (PROTOCOL.md: 4,096 characters).</summary>
    public const int PathMaxLength = ListDirectoryRequest.PathMaxLength;

    public const int MaxSnapshots = 1000;

    public const int MaxPathsPerSnapshot = 64;

    public const int MaxTagsPerSnapshot = 16;

    public const int MaxChanges = 10_000;

    /// <summary>A snapshot id or its prefix: 8 to 64 lowercase hexadecimal digits.</summary>
    public static bool IsSnapshotId(string? value) => value is not null && SnapshotId().IsMatch(value);

    /// <summary>A full snapshot id, as the agent reports it.</summary>
    public static bool IsFullSnapshotId(string? value) => value is not null && FullSnapshotId().IsMatch(value);

    /// <summary>An absolute path of restic's tree, bounded, without NUL; the agent checks its segments.</summary>
    public static bool IsTreePath(string? value) =>
        value is { Length: > 0 and <= PathMaxLength } && value[0] == '/' && !value.Contains('\0', StringComparison.Ordinal);

    [System.Text.RegularExpressions.GeneratedRegex(@"\A[0-9a-f]{8,64}\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex SnapshotId();

    [System.Text.RegularExpressions.GeneratedRegex(@"\A[0-9a-f]{64}\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex FullSnapshotId();
}

/// <summary>A snapshot as the agent reports it; the figures are restic's summary, absent before restic 0.17.</summary>
public sealed record SnapshotInfo(
    string Id,
    DateTimeOffset Time,
    string Hostname,
    IReadOnlyList<string> Paths,
    IReadOnlyList<string> Tags,
    string? Parent,
    long? TotalFilesProcessed,
    long? TotalBytesProcessed,
    long? DataAddedBytes);

/// <summary>Newest first; <see cref="Truncated"/> when older snapshots were left out.</summary>
public sealed record SnapshotListReply(IReadOnlyList<SnapshotInfo> Snapshots, bool Truncated);

public enum SnapshotChangeKind
{
    Added,
    Removed,
    Modified,
    TypeChanged,
    Metadata,
}

/// <summary>A changed path; a directory ends with <c>/</c>.</summary>
public sealed record SnapshotChange(string Path, SnapshotChangeKind Kind);

/// <summary>restic diff: the changes listed (bounded) and the statistics of all of them.</summary>
public sealed record SnapshotDiffReply(
    IReadOnlyList<SnapshotChange> Changes,
    bool Truncated,
    long ChangedFiles,
    long AddedFiles,
    long AddedDirs,
    long AddedOthers,
    long AddedBytes,
    long RemovedFiles,
    long RemovedDirs,
    long RemovedOthers,
    long RemovedBytes);

/// <summary>What the agent found; never a value of a container's environment variable (S9).</summary>
public sealed record DockerDiscoveryReply(
    string DockerVersion,
    bool Truncated,
    IReadOnlyList<DockerDatabaseContainer> Containers,
    IReadOnlyList<DockerComposeProject> Projects);

/// <summary>What the agent measured: restic's figures, and the destination's quota when rclone reported it.</summary>
public sealed record RepositoryStatsReply(
    ulong StoredBytes,
    ulong UncompressedBytes,
    ulong SnapshotCount,
    ulong? QuotaTotalBytes,
    ulong? QuotaUsedBytes,
    ulong? QuotaFreeBytes,
    ulong? QuotaTrashedBytes);

/// <summary>A request waiting in the send queue of a stream, with the correlation id the agent echoes back.</summary>
public sealed record OutgoingAgentRequest(string CorrelationId, AgentRequest Request);

/// <summary>The status the agent answered with (<c>ResponseStatus</c>).</summary>
public enum AgentReplyStatus
{
    Ok,
    Invalid,
    ForbiddenPath,
    NotFound,
    Busy,
    Unsupported,
    Disabled,
    Internal,

    /// <summary>The tool ran; the destination refused or could not be reached.</summary>
    Destination,
}

public enum FsEntryKind
{
    File,
    Directory,
    Symlink,
    Other,
}

/// <summary>Metadata of one entry: never any content (S4).</summary>
public sealed record FsEntry(string Name, FsEntryKind Type, long SizeBytes, DateTimeOffset? ModifiedAt, bool Readable);

public sealed record DirectoryListing(string Path, IReadOnlyList<FsEntry> Entries, string? NextPageToken);

/// <summary>An answer of the agent, already mapped from the protocol.</summary>
/// <param name="Acknowledged">The answer carries an <c>Ack</c>: success without data.</param>
/// <param name="Message">The agent's text, without secret by contract; empty when none.</param>
/// <param name="RunId">The answer carries a <c>RunAccepted</c>: the id the agent gave the run.</param>
/// <param name="Stats">The answer carries a <c>RepositoryStatsResult</c>.</param>
/// <param name="Docker">The answer carries a <c>DockerDiscoveryResult</c>.</param>
/// <param name="Snapshots">The answer carries a <c>SnapshotList</c> (07a-1).</param>
/// <param name="SnapshotDirectory">The answer carries a directory of a snapshot (07a-1).</param>
/// <param name="Diff">The answer carries a <c>SnapshotDiff</c> (07a-1).</param>
public sealed record AgentReply(
    AgentReplyStatus Status,
    DirectoryListing? Directory = null,
    bool Acknowledged = false,
    string Message = "",
    Guid? RunId = null,
    RepositoryStatsReply? Stats = null,
    DockerDiscoveryReply? Docker = null,
    SnapshotListReply? Snapshots = null,
    DirectoryListing? SnapshotDirectory = null,
    SnapshotDiffReply? Diff = null)
{
    /// <summary>Longest message accepted from the agent; the agent sends 512 characters at most.</summary>
    public const int MessageMaxLength = 1024;

    /// <summary>Most entries in one page (PROTOCOL.md: 500).</summary>
    public const int MaxEntries = 500;

    /// <summary>Longest entry name accepted: a root is listed by its absolute path.</summary>
    public const int NameMaxLength = ListDirectoryRequest.PathMaxLength;

    /// <summary>
    /// The answer fits the request it claims to answer: a listing of the requested path, bounded. Anything else is a
    /// faulty agent; its request fails, the stream stays open.
    /// </summary>
    public bool Answers(AgentRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Message.Length > MessageMaxLength || Message.Contains('\0', StringComparison.Ordinal))
        {
            return false;
        }

        if (Snapshots is not null || SnapshotDirectory is not null || Diff is not null)
        {
            // 07a-1: one result, for its own request, and only with OK.
            return Status == AgentReplyStatus.Ok && !Acknowledged && Directory is null && RunId is null && Stats is null && Docker is null
                && (Snapshots is null ? 0 : 1) + (SnapshotDirectory is null ? 0 : 1) + (Diff is null ? 0 : 1) == 1
                && AnswersSnapshotRequest(request);
        }

        if (Status != AgentReplyStatus.Ok)
        {
            // Only a destination test can fail on the destination's side.
            return Directory is null && !Acknowledged && RunId is null && Stats is null && Docker is null
                && (Status != AgentReplyStatus.Destination || request is TestDestinationRequest);
        }

        if (RunId is { } runId)
        {
            // A restore runs under the id the server chose: the agent echoes it.
            var expected = request is RunJobNowRequest
                || (request is RestoreDatabaseRequest restore && runId == restore.RestoreId)
                || (request is RestoreFilesRequest files && runId == files.RestoreId)
                || (request is CheckRepositoryRequest check && runId == check.CheckId)
                || (request is VerifyRestoreRequest test && runId == test.TestId)
                || (request is ForgetSnapshotsRequest deletion && runId == deletion.DeletionId);
            return expected && runId != Guid.Empty && !Acknowledged && Directory is null && Stats is null && Docker is null;
        }

        if (Stats is not null)
        {
            return request is GetRepositoryStatsRequest && !Acknowledged && Directory is null && Docker is null;
        }

        if (Docker is { } docker)
        {
            return request is DiscoverDockerRequest && !Acknowledged && Directory is null
                && DockerDiscovery.IsValid(docker.DockerVersion, docker.Containers, docker.Projects);
        }

        return request switch
        {
            TestDestinationRequest or CancelRunRequest or SyncScheduleRequest or UpdateAgentRequest => Acknowledged && Directory is null,
            ListDirectoryRequest list => !Acknowledged && Directory is { } listing
                && string.Equals(listing.Path, list.Path, StringComparison.Ordinal)
                && listing.Entries.Count <= MaxEntries
                && (listing.NextPageToken is null || listing.NextPageToken.Length <= ListDirectoryRequest.PageTokenMaxLength)
                && listing.Entries.All(IsValid),
            _ => false,
        };
    }

    private bool AnswersSnapshotRequest(AgentRequest request) => request switch
    {
        ListSnapshotsRequest => Snapshots is { } list
            && list.Snapshots.Count <= SnapshotRequests.MaxSnapshots
            && list.Snapshots.All(IsValid),
        ListSnapshotDirectoryRequest browse => SnapshotDirectory is { } listing
            && string.Equals(listing.Path, browse.Path, StringComparison.Ordinal)
            && listing.Entries.Count <= MaxEntries
            && (listing.NextPageToken is null || listing.NextPageToken.Length <= ListDirectoryRequest.PageTokenMaxLength)
            && listing.Entries.All(IsValid),
        DiffSnapshotsRequest => Diff is { } diff
            && diff.Changes.Count <= SnapshotRequests.MaxChanges
            && diff.Changes.All(c => IsTreeText(c.Path) && Enum.IsDefined(c.Kind))
            && new[] { diff.ChangedFiles, diff.AddedFiles, diff.AddedDirs, diff.AddedOthers, diff.AddedBytes, diff.RemovedFiles, diff.RemovedDirs, diff.RemovedOthers, diff.RemovedBytes }.All(n => n >= 0),
        _ => false,
    };

    private static bool IsValid(SnapshotInfo snapshot) =>
        SnapshotRequests.IsFullSnapshotId(snapshot.Id)
        && (snapshot.Parent is null || SnapshotRequests.IsFullSnapshotId(snapshot.Parent))
        && IsShortText(snapshot.Hostname, allowEmpty: true)
        && snapshot.Paths.Count <= SnapshotRequests.MaxPathsPerSnapshot && snapshot.Paths.All(IsTreeText)
        && snapshot.Tags.Count <= SnapshotRequests.MaxTagsPerSnapshot && snapshot.Tags.All(t => IsShortText(t, allowEmpty: false))
        && snapshot.TotalFilesProcessed is null or >= 0
        && snapshot.TotalBytesProcessed is null or >= 0
        && snapshot.DataAddedBytes is null or >= 0;

    private static bool IsTreeText(string value) =>
        value.Length is > 0 and <= SnapshotRequests.PathMaxLength && !value.Contains('\0', StringComparison.Ordinal);

    private static bool IsShortText(string value, bool allowEmpty) =>
        (allowEmpty || value.Length > 0) && value.Length <= 255 && !value.Contains('\0', StringComparison.Ordinal);

    private static bool IsValid(FsEntry entry) =>
        entry.Name.Length is > 0 and <= NameMaxLength
        && !entry.Name.Contains('\0', StringComparison.Ordinal)
        && Enum.IsDefined(entry.Type)
        && entry.SizeBytes >= 0;
}

/// <summary>Why a request got no answer from the agent.</summary>
public enum AgentCommandFailure
{
    /// <summary>The agent answered: see <see cref="AgentCommandResult.Reply"/>.</summary>
    None,

    /// <summary>The agent has no open stream in this tenant.</summary>
    Offline,

    /// <summary>The stream ended before the answer.</summary>
    Disconnected,

    /// <summary>No answer within <c>CommandTimeout</c>.</summary>
    TimedOut,

    /// <summary>Too many requests already waiting on this stream.</summary>
    QueueFull,

    /// <summary>The agent answered with something that does not fit the request.</summary>
    InvalidResponse,
}

public sealed record AgentCommandResult(AgentCommandFailure Failure, AgentReply? Reply = null)
{
    public static AgentCommandResult Answered(AgentReply reply) => new(AgentCommandFailure.None, reply);

    public static AgentCommandResult Failed(AgentCommandFailure failure) => new(failure);
}

/// <summary>
/// Sends a request on the agent's open stream and waits for its answer, correlated by id, within the command timeout.
/// The tenant comes from the caller's session (S19): an agent of another tenant is never reached.
/// </summary>
public interface IAgentCommands
{
    Task<AgentCommandResult> ListDirectoryAsync(Guid tenantId, Guid agentId, ListDirectoryRequest request, CancellationToken cancellationToken);

    /// <summary>Waits <c>DestinationTestTimeout</c>, longer than the command timeout: rclone talks to the destination.</summary>
    Task<AgentCommandResult> TestDestinationAsync(Guid tenantId, Guid agentId, TestDestinationRequest request, CancellationToken cancellationToken);

    /// <summary>Answered at once by the agent (<c>RunAccepted</c> or a refusal): the run goes on and reports by events.</summary>
    Task<AgentCommandResult> RunJobNowAsync(Guid tenantId, Guid agentId, RunJobNowRequest request, CancellationToken cancellationToken);

    Task<AgentCommandResult> CancelRunAsync(Guid tenantId, Guid agentId, CancelRunRequest request, CancellationToken cancellationToken);

    Task<AgentCommandResult> SyncScheduleAsync(Guid tenantId, Guid agentId, SyncScheduleRequest request, CancellationToken cancellationToken);

    /// <summary>Waits <c>RepositoryStatsTimeout</c>: restic reads the repository's index, rclone asks the destination.</summary>
    Task<AgentCommandResult> GetRepositoryStatsAsync(Guid tenantId, Guid agentId, GetRepositoryStatsRequest request, CancellationToken cancellationToken);

    /// <summary>Waits <c>DockerDiscoveryTimeout</c>: the agent runs a few docker commands, each bounded.</summary>
    Task<AgentCommandResult> DiscoverDockerAsync(Guid tenantId, Guid agentId, DiscoverDockerRequest request, CancellationToken cancellationToken);

    /// <summary>Answered at once by the agent (<c>RunAccepted</c> or a refusal): the restore goes on and reports by events.</summary>
    Task<AgentCommandResult> RestoreDatabaseAsync(Guid tenantId, Guid agentId, RestoreDatabaseRequest request, CancellationToken cancellationToken);

    /// <summary>Answered at once by the agent (<c>RunAccepted</c> or a refusal): the restore goes on and reports by events.</summary>
    Task<AgentCommandResult> RestoreFilesAsync(Guid tenantId, Guid agentId, RestoreFilesRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Sends one of the snapshot readings of 07a-1 (<see cref="ListSnapshotsRequest"/>, <see cref="ListSnapshotDirectoryRequest"/>,
    /// <see cref="DiffSnapshotsRequest"/>) and waits <c>SnapshotCommandTimeout</c>: restic reads the repository's index.
    /// </summary>
    Task<AgentCommandResult> ReadSnapshotsAsync(Guid tenantId, Guid agentId, AgentRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Starts a maintenance operation of 07b (<see cref="CheckRepositoryRequest"/>, <see cref="VerifyRestoreRequest"/>,
    /// <see cref="ForgetSnapshotsRequest"/>): answered at once by the agent (<c>RunAccepted</c> or a refusal); the
    /// operation goes on and reports by events.
    /// </summary>
    Task<AgentCommandResult> StartMaintenanceAsync(Guid tenantId, Guid agentId, AgentRequest request, CancellationToken cancellationToken);

    /// <summary>Answered at once by the agent (<c>Ack</c> or a refusal): the update goes on and reports by events (10b-2).</summary>
    Task<AgentCommandResult> UpdateAgentAsync(Guid tenantId, Guid agentId, UpdateAgentRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// The right of an agent to fetch a destination's secrets (S5): granted by a <see cref="TestDestinationRequest"/> sent
/// to this agent and still waiting for its answer, usable once. It ends with the answer, the timeout or the stream.
/// </summary>
public interface IAgentSecretGrants
{
    /// <summary>True once for the agent's waiting test of this destination under this correlation id; false otherwise.</summary>
    bool TryConsumeDestinationGrant(Guid agentId, string correlationId, Guid destinationId);
}

/// <summary>The request side of an open stream, used by the stream itself (<c>Connect</c>).</summary>
public interface IAgentRequestLink
{
    /// <summary>Requests to write on the stream, in order. Completed when the stream ends.</summary>
    ChannelReader<OutgoingAgentRequest> Outbox { get; }

    /// <summary>Delivers an answer. False when no request waits for this id (late, unknown or already answered).</summary>
    bool TryComplete(string correlationId, AgentReply reply);

    /// <summary>Fails the waiting request: the agent's answer could not be read. False when none waits for this id.</summary>
    bool TryReject(string correlationId);
}
