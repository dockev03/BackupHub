using System.Diagnostics.CodeAnalysis;
using BackupHub.Agent.Browsing;
using BackupHub.Agent.Configuration;
using BackupHub.Agent.Jobs;
using BackupHub.Agent.Processes;
using BackupHub.Agent.Tools;
using BackupHub.Contracts.V1;
using Grpc.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BackupHub.Agent.Snapshots;

/// <summary>
/// Answers <c>ListSnapshots</c>, <c>ListSnapshotDirectory</c> and <c>DiffSnapshots</c> (07a-1, F21, F24): read-only
/// restic commands on a job's repository, with <c>--no-lock</c> so that a run or a prune is never blocked (a reading
/// during a prune may fail: the user asks again). The secrets come from <c>GetJobSecrets</c>, like a run, and go to
/// the environment only (S5). Every request is checked before the secrets are asked; a snapshot must carry the job's
/// tag, so a job only ever shows its own snapshots. Metadata only (S4).
/// </summary>
public sealed partial class SnapshotReader(
    IOptions<AgentOptions> options,
    ToolVersionDetector tools,
    ILogger<SnapshotReader> logger)
{
    /// <summary>Under the server's <c>SnapshotCommandTimeout</c> (5 min by default), so that the agent answers first.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(270);

    /// <summary><c>restic snapshots --json</c> writes one line: enough for thousands of snapshots.</summary>
    public const int KeptSnapshotsOutput = 32 * 1024 * 1024;

    /// <summary>For each restic command; shorter in tests.</summary>
    public TimeSpan Timeout { get; init; } = DefaultTimeout;

    public async Task ListAsync(CommandResponse response, ListSnapshots message, IJobSecretsClient secretsClient, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(message);
        if (SnapshotCommands.TryCreateFilter(message, out var error) is not { } filter)
        {
            Fail(response, ResponseStatus.ErrorInvalid, error);
            return;
        }

        if (await PrepareAsync(response, filter.JobId, secretsClient, cancellationToken) is not { } context)
        {
            return;
        }

        var result = await RunAsync(context, SnapshotCommands.SnapshotsArguments(filter), onLine: null, KeptSnapshotsOutput, cancellationToken);
        if (Failed(response, context, result, "restic snapshots"))
        {
            return;
        }

        if (SnapshotCommands.ParseSnapshots(result.StandardOutput, filter) is not { } list)
        {
            LogUnreadable(logger, filter.JobId, "restic snapshots");
            Fail(response, ResponseStatus.ErrorInternal, "The list of snapshots could not be read.");
            return;
        }

        response.Status = ResponseStatus.Ok;
        response.Snapshots = list;
        LogListed(logger, filter.JobId, list.Snapshots.Count);
    }

    public async Task ListDirectoryAsync(CommandResponse response, ListSnapshotDirectory message, IJobSecretsClient secretsClient, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(message);
        if (!Guid.TryParseExact(message.JobId, "D", out var jobId) || !SnapshotCommands.IsSnapshotId(message.SnapshotId)
            || !SnapshotCommands.IsTreePath(message.Path))
        {
            Fail(response, ResponseStatus.ErrorInvalid, "Invalid job id, snapshot id or path.");
            return;
        }

        EntryKey? after = null;
        if (message.PageToken.Length > 0)
        {
            if (!EntryKey.TryParseToken(message.PageToken, out var key))
            {
                Fail(response, ResponseStatus.ErrorInvalid, "Invalid page token.");
                return;
            }

            after = key;
        }

        if (await PrepareAsync(response, jobId, secretsClient, cancellationToken) is not { } context)
        {
            return;
        }

        var size = message.PageSize == 0 ? SnapshotCommands.DefaultPageSize : (int)Math.Min(message.PageSize, SnapshotCommands.MaxPageSize);
        var page = new DirectoryPage(message.Path, BackupExecutor.JobTag(jobId), after, size);
        var result = await RunAsync(context, SnapshotCommands.LsArguments(message.SnapshotId, message.Path), page.Add, keptOutput: null, cancellationToken);
        if (Failed(response, context, result, "restic ls"))
        {
            return;
        }

        if (page.Snapshot is null || !page.BelongsToJob)
        {
            Fail(response, ResponseStatus.ErrorNotFound, "No such snapshot for this job.");
            return;
        }

        if (page.Self is { } self && self.Type != FsEntryType.Directory)
        {
            Fail(response, ResponseStatus.ErrorInvalid, "This path is not a directory in the snapshot.");
            return;
        }

        if (message.Path != "/" && page.Self is null)
        {
            Fail(response, ResponseStatus.ErrorNotFound, "No such directory in the snapshot.");
            return;
        }

        response.Status = ResponseStatus.Ok;
        response.SnapshotDirectory = page.ToListing();
        LogDirectoryListed(logger, jobId, response.SnapshotDirectory.Entries.Count);
    }

    public async Task DiffAsync(CommandResponse response, DiffSnapshots message, IJobSecretsClient secretsClient, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(message);
        if (!Guid.TryParseExact(message.JobId, "D", out var jobId) || !SnapshotCommands.IsSnapshotId(message.FromSnapshotId)
            || !SnapshotCommands.IsSnapshotId(message.ToSnapshotId))
        {
            Fail(response, ResponseStatus.ErrorInvalid, "Invalid job id or snapshot id.");
            return;
        }

        if (await PrepareAsync(response, jobId, secretsClient, cancellationToken) is not { } context)
        {
            return;
        }

        // restic diff knows no tag: the snapshots are checked first, by id.
        var owned = await RunAsync(context, SnapshotCommands.SnapshotsByIdArguments(message.FromSnapshotId, message.ToSnapshotId), onLine: null, KeptSnapshotsOutput, cancellationToken);
        if (Failed(response, context, owned, "restic snapshots"))
        {
            return;
        }

        var jobTag = BackupExecutor.JobTag(jobId);
        var snapshots = SnapshotCommands.ParseSnapshots(owned.StandardOutput, filter: null)?.Snapshots ?? [];
        bool Owns(string id) => snapshots.Any(s => s.Id.StartsWith(id, StringComparison.Ordinal) && s.Tags.Contains(jobTag));
        if (!Owns(message.FromSnapshotId) || !Owns(message.ToSnapshotId))
        {
            Fail(response, ResponseStatus.ErrorNotFound, "No such snapshot for this job.");
            return;
        }

        var diff = new SnapshotDiff();
        var budget = 0;
        var statistics = false;
        var result = await RunAsync(
            context,
            SnapshotCommands.DiffArguments(message.FromSnapshotId, message.ToSnapshotId),
            line => statistics |= SnapshotCommands.AddDiffLine(line, diff, ref budget),
            keptOutput: null,
            cancellationToken);
        if (Failed(response, context, result, "restic diff"))
        {
            return;
        }

        if (!statistics)
        {
            LogUnreadable(logger, jobId, "restic diff");
            Fail(response, ResponseStatus.ErrorInternal, "The comparison could not be read.");
            return;
        }

        response.Status = ResponseStatus.Ok;
        response.SnapshotDiff = diff;
        LogCompared(logger, jobId, diff.Changes.Count);
    }

    private async Task<ReadContext?> PrepareAsync(CommandResponse response, Guid jobId, IJobSecretsClient secretsClient, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(secretsClient);
        var restic = tools.PathOf(AgentTool.Restic);
        var rclone = tools.PathOf(AgentTool.Rclone);
        if (!File.Exists(restic) || !File.Exists(rclone))
        {
            Fail(response, ResponseStatus.ErrorInternal, "restic or rclone is not installed next to the agent.");
            return null;
        }

        JobSecrets? secrets;
        try
        {
            // Not a run: a fresh id stands for this request in the server's audit.
            secrets = JobSecrets.TryCreate(await secretsClient.GetAsync(jobId, Guid.CreateVersion7(), cancellationToken));
        }
        catch (RpcException e) when (!cancellationToken.IsCancellationRequested)
        {
            LogSecretsRefused(logger, jobId, e.StatusCode);
            Fail(response, ResponseStatus.ErrorInternal, $"The server did not hand over the job secrets ({e.StatusCode}).");
            return null;
        }

        if (secrets is null)
        {
            Fail(response, ResponseStatus.ErrorInvalid, "The server sent a job configuration the agent does not accept.");
            return null;
        }

        var environment = BackupExecutor.BuildEnvironment(secrets, options.Value.DataDirectory);
        Directory.CreateDirectory(environment["TMPDIR"]);
        Directory.CreateDirectory(environment["RESTIC_CACHE_DIR"]);
        Directory.CreateDirectory(environment["RCLONE_CACHE_DIR"]);
        return new ReadContext(jobId, restic, BackupExecutor.GlobalArguments(secrets, rclone), environment, secrets);
    }

    private async Task<ChildProcessResult?> RunAsync(ReadContext context, List<string> arguments, Action<string>? onLine, int? keptOutput, CancellationToken cancellationToken)
    {
        try
        {
            return await ChildProcessRunner.RunAsync(
                new ChildProcessStart(context.Restic, [.. context.Global, .. arguments], context.Environment, Timeout, onLine, KeptOutputLength: keptOutput),
                cancellationToken);
        }
        catch (ChildProcessStartException e)
        {
            LogToolFailedToStart(logger, e.InnerException?.Message ?? e.Message);
            return null;
        }
    }

    /// <summary>Fills <paramref name="response"/> when restic did not succeed; true then.</summary>
    private bool Failed(CommandResponse response, ReadContext context, [NotNullWhen(false)] ChildProcessResult? result, string command)
    {
        if (result is null)
        {
            Fail(response, ResponseStatus.ErrorInternal, "restic could not be started.");
            return true;
        }

        if (result.TimedOut)
        {
            LogToolFailed(logger, context.JobId, command, -1);
            Fail(response, ResponseStatus.ErrorInternal, $"{command} did not finish within {Timeout.TotalMinutes:0.#} min.");
            return true;
        }

        if (result.ExitCode == 0)
        {
            return false;
        }

        LogToolFailed(logger, context.JobId, command, result.ExitCode);
        if (result.ExitCode == BackupExecutor.ExitRepositoryMissing)
        {
            Fail(response, ResponseStatus.ErrorNotFound, "The repository does not exist yet: no run created it.");
        }
        else if (SnapshotCommands.IsSnapshotMissing(result.StandardError))
        {
            Fail(response, ResponseStatus.ErrorNotFound, "No such snapshot for this job.");
        }
        else if (SnapshotCommands.IsSnapshotAmbiguous(result.StandardError))
        {
            Fail(response, ResponseStatus.ErrorInvalid, "This short snapshot id matches several snapshots.");
        }
        else
        {
            Fail(response, ResponseStatus.ErrorInternal,
                BackupExecutor.Summarize(result.StandardError, context.Secrets) ?? $"{command} failed with exit code {result.ExitCode}.");
        }

        return true;
    }

    private static void Fail(CommandResponse response, ResponseStatus status, string message)
    {
        response.ClearResult();
        response.Status = status;
        response.Message = message;
    }

    private sealed record ReadContext(Guid JobId, string Restic, List<string> Global, Dictionary<string, string> Environment, JobSecrets Secrets);

    /// <summary>
    /// The page of a directory, chosen while restic writes: the smallest keys after the token, without keeping the
    /// whole directory in memory. The node of the directory itself tells whether it exists and is a directory.
    /// </summary>
    private sealed class DirectoryPage(string path, string jobTag, EntryKey? after, int size)
    {
        private readonly PriorityQueue<FsEntry, EntryKey> _page = new(size + 1, Comparer<EntryKey>.Create((a, b) => b.CompareTo(a)));

        public SnapshotInfo? Snapshot { get; private set; }

        public bool BelongsToJob { get; private set; }

        public FsEntry? Self { get; private set; }

        public void Add(string line)
        {
            if (Snapshot is null)
            {
                if (SnapshotCommands.ParseSnapshotLine(line) is { } snapshot)
                {
                    Snapshot = snapshot;
                    BelongsToJob = snapshot.Tags.Contains(jobTag);
                }

                return;
            }

            if (!BelongsToJob || SnapshotCommands.ParseNode(line) is not { } node)
            {
                return;
            }

            if (string.Equals(node.Path, path, StringComparison.Ordinal))
            {
                Self = node.Entry;
                return;
            }

            if (!string.Equals(SnapshotCommands.ParentOf(node.Path), path, StringComparison.Ordinal))
            {
                return;
            }

            var key = new EntryKey(node.Entry.Type == FsEntryType.Directory ? 0 : 1, node.Entry.Name);
            if (after is { } cursor && key <= cursor)
            {
                return;
            }

            _page.Enqueue(node.Entry, key);
            if (_page.Count > size + 1)
            {
                _page.Dequeue();
            }
        }

        public DirectoryListing ToListing()
        {
            var selected = new List<(FsEntry Entry, EntryKey Key)>(_page.Count);
            while (_page.TryDequeue(out var entry, out var key))
            {
                selected.Add((entry, key));
            }

            selected.Reverse();
            var listing = new DirectoryListing { Path = path };
            listing.Entries.AddRange(selected.Take(size).Select(s => s.Entry));
            if (selected.Count > size)
            {
                listing.NextPageToken = selected[size - 1].Key.ToToken();
            }

            return listing;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Snapshots of job {JobId}: the server refused the secrets ({StatusCode})")]
    private static partial void LogSecretsRefused(ILogger logger, Guid jobId, StatusCode statusCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Snapshots: restic could not be started: {Reason}")]
    private static partial void LogToolFailedToStart(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Snapshots of job {JobId}: {Command} failed (exit code {ExitCode}, -1 for a timeout)")]
    private static partial void LogToolFailed(ILogger logger, Guid jobId, string command, int exitCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Snapshots of job {JobId}: the output of {Command} could not be read")]
    private static partial void LogUnreadable(ILogger logger, Guid jobId, string command);

    [LoggerMessage(Level = LogLevel.Information, Message = "Snapshots of job {JobId} listed ({Count})")]
    private static partial void LogListed(ILogger logger, Guid jobId, int count);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Snapshot directory of job {JobId} listed ({Count} entries)")]
    private static partial void LogDirectoryListed(ILogger logger, Guid jobId, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Snapshots of job {JobId} compared ({Count} changes listed)")]
    private static partial void LogCompared(ILogger logger, Guid jobId, int count);
}
