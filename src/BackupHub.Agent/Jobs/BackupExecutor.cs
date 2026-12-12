using BackupHub.Agent.Browsing;
using BackupHub.Agent.Configuration;
using BackupHub.Agent.Databases;
using BackupHub.Agent.Destinations;
using BackupHub.Agent.Docker;
using BackupHub.Agent.Processes;
using BackupHub.Agent.Tools;
using Grpc.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BackupHub.Agent.Jobs;

/// <summary>What to back up: the job as the agent received it. Nothing here is trusted before <see cref="BackupExecutor"/> checks it.</summary>
/// <param name="UploadLimitKiBPerSecond">restic <c>--limit-upload</c>, worked out at the start of the run (<see cref="BandwidthPlan"/>); null means unlimited.</param>
/// <param name="Retention">What to forget after a successful backup; null keeps everything.</param>
public sealed record BackupRequest(
    Guid JobId,
    Guid RunId,
    IReadOnlyList<string> Sources,
    IReadOnlyList<string> Excludes,
    int? UploadLimitKiBPerSecond = null,
    RetentionPlan? Retention = null)
{
    /// <summary>Sources of a kind this agent does not know (sent by a newer server): the run is refused.</summary>
    public int UnsupportedSources { get; init; }

    /// <summary>The database sources as received (06a-3): checked by <see cref="DatabaseTarget.TryCreate"/> before anything runs.</summary>
    public IReadOnlyList<Contracts.V1.DatabaseSource> DatabaseSources { get; init; } = [];

    /// <summary>The Compose project sources as received (06c): the folder comes from the local registry, never from here.</summary>
    public IReadOnlyList<Contracts.V1.ComposeProjectSource> ComposeSources { get; init; } = [];

    /// <summary>The Compose project to stop during the backup (06c, F04); null: none.</summary>
    public Contracts.V1.DockerConsistency? DockerConsistency { get; init; }
}

/// <summary>A Compose project source checked by the agent: its folder from the registry, resolved within the roots.</summary>
public sealed record ComposeTarget(string Project, string Folder, bool IncludeEnvFiles);

/// <summary>
/// The retention applied after a successful backup (PHASE-05): <c>restic forget</c> on the job's snapshots with the
/// <c>--keep-*</c> above 0, and <c>--prune</c> when <paramref name="Prune"/> (each run, or weekly: decided by the caller).
/// </summary>
public sealed record RetentionPlan(uint KeepLast, uint KeepDaily, uint KeepWeekly, uint KeepMonthly, uint KeepYearly, bool Prune)
{
    /// <summary>The S15 default: snapshots younger than 7 days are always kept when the server sends no other value.</summary>
    public const int DefaultMinimumAgeDays = 7;

    /// <summary>The highest minimum age the agent applies (07b: the tenant's setting, 1 to 365 days).</summary>
    public const int MaxMinimumAgeDays = 365;

    /// <summary>
    /// Snapshots younger than this many days are always kept (SECURITY.md S15): a policy cannot delete a recent snapshot.
    /// 07b (F26): the tenant's setting, <c>keep_within_days</c>; never below 1 day.
    /// </summary>
    public int MinimumAgeDays { get; init; } = DefaultMinimumAgeDays;

    /// <summary>The plan of a job's policy, or null when it keeps everything (absent or all 0).</summary>
    public static RetentionPlan? From(Contracts.V1.RetentionPolicy? policy, bool prune)
    {
        if (policy is null || (policy.KeepLast | policy.KeepDaily | policy.KeepWeekly | policy.KeepMonthly | policy.KeepYearly) == 0)
        {
            return null;
        }

        return new RetentionPlan(policy.KeepLast, policy.KeepDaily, policy.KeepWeekly, policy.KeepMonthly, policy.KeepYearly, prune)
        {
            MinimumAgeDays = policy.KeepWithinDays == 0 ? DefaultMinimumAgeDays : (int)Math.Min(policy.KeepWithinDays, MaxMinimumAgeDays),
        };
    }
}

/// <summary>Why a run failed, for the logs and the tests; the server gets <see cref="BackupOutcome.ErrorMessage"/>.</summary>
public enum BackupFailure
{
    /// <summary>The request itself: no source, too many, malformed exclusion.</summary>
    InvalidRequest,

    /// <summary>A source is outside the roots, excluded, missing or malformed (checked by the agent, links resolved).</summary>
    SourceRefused,

    /// <summary>restic or rclone is not next to the agent, or cannot be started.</summary>
    ToolMissing,

    /// <summary>restic is older than <see cref="ResticRequirement.MinimumVersion"/>.</summary>
    ToolTooOld,

    /// <summary><c>GetJobSecrets</c> refused, or its answer does not fit the rules.</summary>
    SecretsRefused,

    /// <summary>The repository refused us: wrong password, or locked by another process.</summary>
    Repository,

    /// <summary>restic failed (destination unreachable, fatal error...).</summary>
    Restic,

    /// <summary>The pre-hook failed and the job does not continue on that failure: restic never ran.</summary>
    PreHook,

    /// <summary>A database source is malformed, or the agent's configuration refuses it (Docker, registry, clients).</summary>
    DatabaseRefused,

    /// <summary>A database dump failed (credentials, listing, client error): the other snapshots of the run stay.</summary>
    Dump,

    /// <summary>A Compose source or the project to stop is refused by the agent (configuration, registry, roots).</summary>
    DockerRefused,

    /// <summary>The Compose project could not be stopped, stayed stopped too long, or could not be started again.</summary>
    DockerStop,
}

/// <param name="Summary">The restic summary of a successful backup.</param>
/// <param name="ErrorMessage">Why it failed, without secret, bounded; on success, a warning or null.</param>
/// <param name="UnreadableFiles">Success with files restic could not read (exit code 3), when it said how many.</param>
public sealed record BackupOutcome(
    bool Succeeded,
    BackupFailure? Failure,
    ResticSummary? Summary,
    string? ErrorMessage,
    bool Incomplete = false,
    long UnreadableFiles = 0,
    bool RepositoryInitialized = false,
    bool Pruned = false);

/// <summary>
/// Runs one backup with restic (PHASE-04, sub-step 04c-1): checks every source against the local roots with links
/// resolved (SECURITY.md S4), fetches the secrets of the job (<c>GetJobSecrets</c>, S5), then
/// <c>restic snapshots</c> -> <c>restic init</c> when the repository does not exist -> <c>restic backup --json</c>
/// -> <c>restic forget</c> (and <c>--prune</c>) when the job has a retention policy (05a-2). Secrets go to restic's environment only, never to its arguments; rclone is the transport and keeps its
/// configuration in memory. Database sources (06a-3): after the paths, each database becomes its own snapshot,
/// streamed by <c>restic backup --stdin-from-command</c> from the dump client (<see cref="DatabaseDumper"/>), nothing
/// written to disk. Compose project sources (06c, F05): one snapshot per project folder, tagged
/// <c>bh-compose:&lt;project&gt;</c>. A job that stops a Compose project (F04) dumps its databases first, then backs up
/// its paths and Compose sources while the project is stopped (<see cref="ComposeStopper"/>).
/// </summary>
public sealed partial class BackupExecutor(
    IOptions<AgentOptions> options,
    ToolVersionDetector tools,
    PathGuard guard,
    ILogger<BackupExecutor> logger,
    DatabaseDumper? databases = null,
    DiscoveredContainers? registry = null,
    ComposeStopper? stopper = null)
{
    public const int MaxSources = 64;

    public const int MaxExcludes = 128;

    public const int MaxExcludeLength = 1024;

    /// <summary>Longest message sent back to the server.</summary>
    public const int MaxMessageLength = DestinationTester.MaxMessageLength;

    /// <summary>restic: the repository does not exist (0.17 and later).</summary>
    public const int ExitRepositoryMissing = 10;

    /// <summary>restic: the backup finished but some files could not be read.</summary>
    public const int ExitIncomplete = 3;

    public const int ExitLockFailed = 11;

    public const int ExitWrongPassword = 12;

    /// <summary>For <c>snapshots</c> and <c>init</c>; the backup itself has no time limit (decision 04c: only cancellation stops it).</summary>
    public static readonly TimeSpan DefaultRepositoryTimeout = TimeSpan.FromMinutes(10);

    /// <summary><see cref="DefaultRepositoryTimeout"/>; shorter in tests.</summary>
    public TimeSpan RepositoryTimeout { get; init; } = DefaultRepositoryTimeout;

    /// <summary>On cancellation, how long restic has after <c>SIGINT</c> to stop cleanly before it is killed (decision 04c, not under Windows).</summary>
    public static readonly TimeSpan DefaultStopGracePeriod = TimeSpan.FromSeconds(10);

    /// <summary><see cref="DefaultStopGracePeriod"/>; shorter in tests.</summary>
    public TimeSpan StopGracePeriod { get; init; } = DefaultStopGracePeriod;

    /// <summary>Start of the warning of a successful backup whose retention failed.</summary>
    private const string RetentionFailedPrefix = "Snapshot created, but the retention failed: ";

    /// <summary>The job tag restic puts on every snapshot of a job.</summary>
    public static string JobTag(Guid jobId) => $"bh-job:{jobId:D}";

    /// <summary>The tag of a Compose project's folder snapshot (06c).</summary>
    public static string ComposeTag(string project) => $"bh-compose:{project}";

    /// <param name="progress">Every <c>status</c> message restic prints, on its reading task; throttling is the caller's.</param>
    /// <exception cref="OperationCanceledException">Cancelled: restic was stopped.</exception>
    public async Task<BackupOutcome> RunAsync(BackupRequest request, IJobSecretsClient secretsClient, IProgress<ResticStatus>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(secretsClient);
        if (CheckRequest(request) is { } invalid)
        {
            LogRefused(logger, request.JobId, request.RunId, BackupFailure.InvalidRequest);
            return Failed(BackupFailure.InvalidRequest, invalid);
        }

        // Before any secret is fetched: a refused source costs nothing and reveals nothing.
        if (CheckSources(request.Sources) is { } refused)
        {
            LogRefused(logger, request.JobId, request.RunId, BackupFailure.SourceRefused);
            return Failed(BackupFailure.SourceRefused, refused);
        }

        var targets = new List<DatabaseTarget>(request.DatabaseSources.Count);
        foreach (var source in request.DatabaseSources)
        {
            var target = DatabaseTarget.TryCreate(source, out var error);
            var local = target is null ? error
                : databases is null ? "Database backups are not available on this agent."
                : databases.CheckLocally(target);
            if (local is null && target!.Engine == Contracts.V1.DbEngine.Sqlite)
            {
                local = CheckSqliteFile(target, out var real);
                target = target with { FilePath = real };
            }

            if (local is not null)
            {
                LogRefused(logger, request.JobId, request.RunId, BackupFailure.DatabaseRefused);
                return Failed(BackupFailure.DatabaseRefused, Bound(local));
            }

            targets.Add(target!);
        }

        if (CheckCompose(request, out var composeTargets) is { } composeRefused)
        {
            LogRefused(logger, request.JobId, request.RunId, BackupFailure.DockerRefused);
            return Failed(BackupFailure.DockerRefused, Bound(composeRefused));
        }

        var restic = tools.PathOf(AgentTool.Restic);
        var rclone = tools.PathOf(AgentTool.Rclone);
        if (!File.Exists(restic) || !File.Exists(rclone))
        {
            LogToolMissing(logger, request.JobId, request.RunId);
            return Failed(BackupFailure.ToolMissing, "restic or rclone is not installed next to the agent.");
        }

        if (ResticRequirement.Refusal(tools.LastResticVersion) is { } tooOld)
        {
            LogRefused(logger, request.JobId, request.RunId, BackupFailure.ToolTooOld);
            return Failed(BackupFailure.ToolTooOld, tooOld);
        }

        JobSecrets? secrets;
        try
        {
            secrets = JobSecrets.TryCreate(await secretsClient.GetAsync(request.JobId, request.RunId, cancellationToken));
        }
        catch (RpcException e) when (!cancellationToken.IsCancellationRequested)
        {
            LogSecretsRefused(logger, request.JobId, request.RunId, e.StatusCode);
            return Failed(BackupFailure.SecretsRefused, e.StatusCode == StatusCode.Unavailable
                ? "The server is unreachable: the job secrets are not available."
                : $"The server did not hand over the job secrets ({e.StatusCode}).");
        }

        if (secrets is null)
        {
            LogSecretsInvalid(logger, request.JobId, request.RunId);
            return Failed(BackupFailure.SecretsRefused, "The server sent a job configuration the agent does not accept.");
        }

        var environment = BuildEnvironment(secrets, options.Value.DataDirectory);
        try
        {
            return await RunResticAsync(request, targets, composeTargets, secrets, restic, rclone, environment, progress, cancellationToken);
        }
        catch (ChildProcessStartException e)
        {
            LogResticFailedToStart(logger, e.InnerException?.Message ?? e.Message);
            return Failed(BackupFailure.ToolMissing, "restic could not be started.");
        }
    }

    /// <summary>
    /// restic's whole environment: rclone's (remote variables, private temporary directory, proxies and certificates)
    /// plus the password, a private cache, rclone's configuration file on the null device and one progress line per second.
    /// </summary>
    public static Dictionary<string, string> BuildEnvironment(JobSecrets secrets, string dataDirectory)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(dataDirectory);
        var temporary = Path.Combine(dataDirectory, "tmp");
        var environment = DestinationTester.BuildEnvironment(secrets.Rclone, temporary);
        environment["RESTIC_PASSWORD"] = secrets.Password;
        environment["RESTIC_CACHE_DIR"] = Path.Combine(dataDirectory, "cache", "restic");
        environment["RESTIC_PROGRESS_FPS"] = "1";
        // rclone (started by restic) keeps its configuration in memory: a refreshed token is never written.
        environment["RCLONE_CONFIG"] = NullDevice;
        environment["RCLONE_CACHE_DIR"] = Path.Combine(temporary, "rclone-cache");
        return environment;
    }

    /// <summary>The options every restic command starts with: the repository and the rclone binary, never a secret.</summary>
    public static List<string> GlobalArguments(JobSecrets secrets, string rclonePath)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        return ["-r", secrets.Repository, "-o", $"rclone.program={rclonePath}", "--json"];
    }

    /// <summary>
    /// <c>backup</c>: the job tag, the agent's data directory always excluded (its keys, decision 04c), the upload limit
    /// when there is one (F12, a number we computed, never text from the server), each exclusion
    /// as <c>--exclude=value</c> (a value starting with <c>-</c> stays a value), then <c>--</c> and the sources.
    /// </summary>
    public static List<string> BackupArguments(BackupRequest request, string dataDirectory)
    {
        ArgumentNullException.ThrowIfNull(request);
        List<string> arguments = ["backup", "--tag", JobTag(request.JobId), $"--exclude={dataDirectory}"];
        if (request.UploadLimitKiBPerSecond is > 0 and var limit)
        {
            arguments.Add($"--limit-upload={limit.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
        }

        arguments.AddRange(request.Excludes.Select(pattern => $"--exclude={pattern}"));
        if (OperatingSystem.IsWindows())
        {
            // A VSS snapshot: open files (databases, mail) are read in a consistent state.
            arguments.Add("--use-fs-snapshot");
        }

        arguments.Add("--");
        arguments.AddRange(request.Sources);
        return arguments;
    }

    /// <summary>
    /// <c>backup</c> of a Compose project's folder (06c): like <see cref="BackupArguments"/> with the
    /// <c>bh-compose:</c> tag, and the <c>.env</c> and <c>.env.*</c> files under the folder excluded when the source asks.
    /// The folder comes from the agent's registry and was resolved within its roots; it has no pattern character when
    /// the exclusion is used (<see cref="CheckCompose"/>).
    /// </summary>
    public static List<string> ComposeBackupArguments(BackupRequest request, ComposeTarget target, string dataDirectory)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(target);
        List<string> arguments = ["backup", "--tag", JobTag(request.JobId), "--tag", ComposeTag(target.Project), $"--exclude={dataDirectory}"];
        if (request.UploadLimitKiBPerSecond is > 0 and var limit)
        {
            arguments.Add($"--limit-upload={limit.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
        }

        arguments.AddRange(request.Excludes.Select(pattern => $"--exclude={pattern}"));
        if (!target.IncludeEnvFiles)
        {
            arguments.Add($"--exclude={Path.Combine(target.Folder, "**", ".env")}");
            arguments.Add($"--exclude={Path.Combine(target.Folder, "**", ".env.*")}");
        }

        if (OperatingSystem.IsWindows())
        {
            arguments.Add("--use-fs-snapshot");
        }

        arguments.Add("--");
        arguments.Add(target.Folder);
        return arguments;
    }

    /// <summary>
    /// <c>forget</c>: the job's snapshots only (its tag), grouped by tags whatever their host or paths: the snapshots of
    /// the paths (job tag alone) form one group, as before 06a-3 (a job whose sources changed keeps its count), and each
    /// database (job tag + <c>bh-db:</c> tag) its own, so every database keeps its own history. The <c>--keep-*</c> above 0, snapshots younger than
    /// <see cref="RetentionPlan.MinimumAgeDays"/> always kept (S15), and <c>--prune</c> with the job's upload limit when due.
    /// Only numbers we produced: nothing here is text from the server.
    /// </summary>
    public static List<string> ForgetArguments(Guid jobId, RetentionPlan retention, int? uploadLimitKiBPerSecond)
    {
        ArgumentNullException.ThrowIfNull(retention);
        List<string> arguments = ["forget", "--tag", JobTag(jobId), "--group-by=tags"];
        void Keep(string option, uint count)
        {
            if (count > 0)
            {
                arguments.Add($"--keep-{option}={count.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
            }
        }

        Keep("last", retention.KeepLast);
        Keep("daily", retention.KeepDaily);
        Keep("weekly", retention.KeepWeekly);
        Keep("monthly", retention.KeepMonthly);
        Keep("yearly", retention.KeepYearly);
        arguments.Add($"--keep-within={retention.MinimumAgeDays.ToString(System.Globalization.CultureInfo.InvariantCulture)}d");
        if (retention.Prune)
        {
            arguments.Add("--prune");
            if (uploadLimitKiBPerSecond is > 0 and var limit)
            {
                arguments.Add($"--limit-upload={limit.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
            }
        }

        return arguments;
    }

    /// <summary>The last non-empty line of restic's error output, every secret masked, bounded; null when there is none.</summary>
    public static string? Summarize(string standardError, JobSecrets secrets)
    {
        ArgumentNullException.ThrowIfNull(standardError);
        ArgumentNullException.ThrowIfNull(secrets);
        return DestinationTester.Summarize(secrets.Mask(standardError), secrets.Rclone);
    }

    private static string NullDevice => OperatingSystem.IsWindows() ? "NUL" : "/dev/null";

    private static string? CheckRequest(BackupRequest request)
    {
        if (request.UnsupportedSources > 0)
        {
            return "The job has a source of a type this agent does not support: update the agent.";
        }

        var count = request.Sources.Count + request.DatabaseSources.Count + request.ComposeSources.Count;
        if (count is 0 or > MaxSources)
        {
            return $"A job has 1 to {MaxSources} sources.";
        }

        if (request.Excludes.Count > MaxExcludes
            || request.Excludes.Any(e => e.Length is 0 or > MaxExcludeLength || e.Any(char.IsControl)))
        {
            return $"A job has at most {MaxExcludes} exclusions of 1 to {MaxExcludeLength} characters.";
        }

        return null;
    }

    /// <summary>
    /// The Compose sources and the project to stop, before any secret (S4, S10): the Docker integration enabled locally
    /// (and <c>docker.allowStopContainers</c> to stop), each project in the registry of the last discovery with a known
    /// folder, that folder within the roots and not excluded (links resolved). The folder is the registry's, never the
    /// server's. Null when everything is accepted.
    /// </summary>
    private string? CheckCompose(BackupRequest request, out List<ComposeTarget> targets)
    {
        targets = new List<ComposeTarget>(request.ComposeSources.Count);
        if (request.DockerConsistency is { } consistency)
        {
            if (stopper is null)
            {
                return "Stopping a Compose project is not available on this agent.";
            }

            if (stopper.Refusal(consistency.Project, consistency.MaxStopSeconds) is { } refusal)
            {
                return refusal;
            }
        }

        if (request.ComposeSources.Count == 0)
        {
            return null;
        }

        if (!options.Value.Docker.Enabled || registry is null)
        {
            return "The job backs up a Compose project, but docker.enabled is not set in agent.json.";
        }

        foreach (var source in request.ComposeSources)
        {
            if (!DockerNames.IsComposeProject(source.Project))
            {
                return "A Compose project source has an invalid name.";
            }

            if (targets.Any(t => string.Equals(t.Project, source.Project, StringComparison.Ordinal)))
            {
                return $"The Compose project {source.Project} appears in two sources.";
            }

            var project = registry.FindProject(source.Project);
            if (project is null || project.WorkingDir.Length == 0)
            {
                return $"The Compose project {source.Project} is not in the agent's last Docker discovery, or its folder is unknown: run a discovery.";
            }

            if (!source.IncludeEnvFiles && project.WorkingDir.AsSpan().IndexOfAny(OperatingSystem.IsWindows() ? "*?[" : "*?[\\") >= 0)
            {
                return $"The folder of the Compose project {source.Project} has a pattern character: its .env files cannot be left out.";
            }

            try
            {
                guard.ResolveSource(project.WorkingDir);
            }
            catch (BrowsingException e)
            {
                return $"The folder of the Compose project {source.Project} is refused by the agent: {project.WorkingDir} ({e.Message})";
            }

            targets.Add(new ComposeTarget(source.Project, project.WorkingDir, source.IncludeEnvFiles));
        }

        return null;
    }

    /// <summary>
    /// A SQLite file is read like a path source (SECURITY.md S4): inside a root and not excluded, as written and once
    /// links are resolved, and a file. <paramref name="real"/> is the resolved path, the one <c>sqlite3</c> opens.
    /// </summary>
    private string? CheckSqliteFile(DatabaseTarget target, out string? real)
    {
        real = null;
        try
        {
            real = guard.ResolveSource(target.FilePath!);
        }
        catch (BrowsingException e)
        {
            return $"The SQLite file of database instance {target.InstanceId} is refused by the agent: {target.FilePath} ({e.Message})";
        }

        return File.Exists(real) ? null : $"The SQLite file of database instance {target.InstanceId} is not a file: {target.FilePath}";
    }

    /// <summary>Every source, as written and once resolved, inside a root and not excluded; the first refusal wins.</summary>
    private string? CheckSources(IReadOnlyList<string> sources)
    {
        foreach (var source in sources)
        {
            try
            {
                guard.ResolveSource(source);
            }
            catch (BrowsingException e)
            {
                // The path comes from the server and is no secret: it helps the administrator fix the job.
                var message = $"Source refused by the agent: {source} ({e.Message})";
                return message.Length <= MaxMessageLength ? message : message[..(MaxMessageLength - 1)] + "…";
            }
        }

        return null;
    }

    private async Task<BackupOutcome> RunResticAsync(
        BackupRequest request,
        List<DatabaseTarget> targets,
        List<ComposeTarget> composeTargets,
        JobSecrets secrets,
        string restic,
        string rclone,
        Dictionary<string, string> environment,
        IProgress<ResticStatus>? progress,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(environment["TMPDIR"]);
        Directory.CreateDirectory(environment["RESTIC_CACHE_DIR"]);
        Directory.CreateDirectory(environment["RCLONE_CACHE_DIR"]);
        var global = GlobalArguments(secrets, rclone);

        var snapshots = await ChildProcessRunner.RunAsync(
            new ChildProcessStart(restic, [.. global, "snapshots", "--latest", "1"], environment, RepositoryTimeout, GracefulStop: StopGracePeriod),
            cancellationToken);
        var initialized = false;
        if (snapshots.TimedOut)
        {
            return RepositoryFailed(request, secrets, snapshots, "snapshots");
        }

        if (snapshots.ExitCode == ExitRepositoryMissing)
        {
            var init = await ChildProcessRunner.RunAsync(new ChildProcessStart(restic, [.. global, "init"], environment, RepositoryTimeout, GracefulStop: StopGracePeriod),
                cancellationToken);
            if (init.TimedOut || init.ExitCode != 0)
            {
                return RepositoryFailed(request, secrets, init, "init");
            }

            initialized = true;
            LogInitialized(logger, request.JobId, request.RunId);
        }
        else if (snapshots.ExitCode != 0)
        {
            return RepositoryFailed(request, secrets, snapshots, "snapshots");
        }

        var totals = new RunTotals();
        BackupOutcome? failed;
        if (request.DockerConsistency is { } consistency)
        {
            // The dumps need the database containers running: they go first, then the files while the project is stopped.
            failed = await DumpAllAsync(request, targets, secrets, restic, global, environment, totals, cancellationToken)
                ?? await BackUpWhileStoppedAsync(request, consistency, composeTargets, secrets, restic, global, environment, totals, progress, cancellationToken);
        }
        else
        {
            failed = await BackUpFilesAsync(request, composeTargets, secrets, restic, global, environment, totals, progress, cancellationToken)
                ?? await DumpAllAsync(request, targets, secrets, restic, global, environment, totals, cancellationToken);
        }

        if (failed is not null)
        {
            // The snapshots made before stay; the retention waits for a complete run.
            return failed with { RepositoryInitialized = initialized };
        }

        if (totals.Incomplete)
        {
            totals.Warnings.Insert(0, totals.ErrorCount > 0
                ? $"Snapshot created, but {totals.ErrorCount} file(s) could not be read."
                : "Snapshot created, but some files could not be read.");
        }

        var warning = totals.Warnings.Count == 0 ? null : Bound(string.Join(' ', totals.Warnings));
        var outcome = new BackupOutcome(true, null, totals.Summary(), warning, totals.Incomplete, totals.ErrorCount, initialized);
        return request.Retention is { } retention
            ? await ForgetAsync(request, retention, secrets, restic, global, environment, outcome, cancellationToken)
            : outcome;
    }

    /// <summary>
    /// The paths and Compose sources while the project is stopped (F04). Beyond the longest stop the backup is cancelled
    /// and the run fails; a failed restart fails the run too, its message first: the administrator must look at it.
    /// </summary>
    private async Task<BackupOutcome?> BackUpWhileStoppedAsync(
        BackupRequest request,
        Contracts.V1.DockerConsistency consistency,
        List<ComposeTarget> composeTargets,
        JobSecrets secrets,
        string restic,
        List<string> global,
        Dictionary<string, string> environment,
        RunTotals totals,
        IProgress<ResticStatus>? progress,
        CancellationToken cancellationToken)
    {
        StoppedPhase<BackupOutcome?> phase;
        try
        {
            phase = await stopper!.RunStoppedAsync(
                consistency.Project,
                TimeSpan.FromSeconds(consistency.MaxStopSeconds),
                token => BackUpFilesAsync(request, composeTargets, secrets, restic, global, environment, totals, progress, token),
                cancellationToken);
        }
        catch (DockerException e)
        {
            LogStopFailed(logger, request.JobId, request.RunId, consistency.Project);
            return Failed(BackupFailure.DockerStop, Bound($"The Compose project {consistency.Project} could not be stopped: {e.Message}"));
        }

        var failed = phase.Overran
            ? Failed(BackupFailure.DockerStop, $"The Compose project {consistency.Project} stayed stopped longer than {consistency.MaxStopSeconds} s: its containers were started again and the backup was stopped.")
            : phase.Result;
        if (phase.RestartError is { } restart)
        {
            return Failed(BackupFailure.DockerStop, Bound(failed?.ErrorMessage is { } earlier ? $"{restart} {earlier}" : restart));
        }

        return failed;
    }

    /// <summary>The paths in one snapshot, then each Compose project's folder in its own; null when all succeeded.</summary>
    private async Task<BackupOutcome?> BackUpFilesAsync(
        BackupRequest request,
        List<ComposeTarget> composeTargets,
        JobSecrets secrets,
        string restic,
        List<string> global,
        Dictionary<string, string> environment,
        RunTotals totals,
        IProgress<ResticStatus>? progress,
        CancellationToken cancellationToken)
    {
        var dataDirectory = options.Value.DataDirectory;
        if (request.Sources.Count > 0)
        {
            var (summary, failed) = await BackUpAsync(BackupArguments(request, dataDirectory), "backup", secrets, restic, global, environment, totals, progress, cancellationToken);
            if (failed is not null)
            {
                LogResticFailed(logger, request.JobId, request.RunId, "backup", failed.Value.ExitCode);
                return failed.Value.Outcome;
            }

            LogBackedUp(logger, request.JobId, request.RunId, totals.Incomplete, summary!.FilesNew, summary.FilesChanged, summary.DataAddedBytes);
            totals.Paths = summary;
            totals.Add(summary);
        }

        foreach (var target in composeTargets)
        {
            var (summary, failed) = await BackUpAsync(
                ComposeBackupArguments(request, target, dataDirectory), $"backup of the Compose project {target.Project}", secrets, restic, global, environment, totals, progress, cancellationToken);
            if (failed is not null)
            {
                LogResticFailed(logger, request.JobId, request.RunId, "backup (Compose)", failed.Value.ExitCode);
                return failed.Value.Outcome;
            }

            LogComposeBackedUp(logger, request.JobId, request.RunId, target.Project, summary!.DataAddedBytes);
            totals.Paths ??= summary;
            totals.Add(summary);
        }

        return null;
    }

    /// <summary>One <c>restic backup</c> of files: its summary, or the failure (exit code 3 is a success with unreadable files).</summary>
    private async Task<(ResticSummary? Summary, (BackupOutcome Outcome, int ExitCode)? Failed)> BackUpAsync(
        List<string> arguments,
        string what,
        JobSecrets secrets,
        string restic,
        List<string> global,
        Dictionary<string, string> environment,
        RunTotals totals,
        IProgress<ResticStatus>? progress,
        CancellationToken cancellationToken)
    {
        ResticSummary? summary = null;
        var start = new ChildProcessStart(
            restic,
            [.. global, .. arguments],
            environment,
            Timeout.InfiniteTimeSpan,
            line =>
            {
                switch (ResticOutput.Parse(line))
                {
                    case ResticStatus status:
                        totals.ErrorCount = Math.Max(totals.ErrorCount, status.ErrorCount);
                        progress?.Report(status);
                        break;
                    case ResticSummary last:
                        summary = last;
                        break;
                }
            },
            StopGracePeriod);
        var backup = await ChildProcessRunner.RunAsync(start, cancellationToken);
        if (backup.ExitCode is not (0 or ExitIncomplete) || summary is null)
        {
            var failure = backup.ExitCode is ExitWrongPassword or ExitLockFailed ? BackupFailure.Repository : BackupFailure.Restic;
            return (null, (Failed(failure, Summarize(backup.StandardError, secrets) ?? $"restic {what} failed with exit code {backup.ExitCode}."), backup.ExitCode));
        }

        totals.Incomplete |= backup.ExitCode == ExitIncomplete;
        return (summary, null);
    }

    /// <summary>Each database source in turn; null when all succeeded.</summary>
    private async Task<BackupOutcome?> DumpAllAsync(
        BackupRequest request,
        List<DatabaseTarget> targets,
        JobSecrets secrets,
        string restic,
        List<string> global,
        Dictionary<string, string> environment,
        RunTotals totals,
        CancellationToken cancellationToken)
    {
        foreach (var target in targets)
        {
            if (await DumpAsync(request, target, secrets, restic, global, environment, totals, cancellationToken) is { } dumpFailed)
            {
                return dumpFailed;
            }
        }

        return null;
    }

    /// <summary>
    /// The retention after a successful backup. The snapshot exists whatever happens here: a failure, a timeout or a
    /// cancellation leaves the run SUCCEEDED with a warning (decision 05a-2), the next success tries again.
    /// </summary>
    private async Task<BackupOutcome> ForgetAsync(
        BackupRequest request,
        RetentionPlan retention,
        JobSecrets secrets,
        string restic,
        List<string> global,
        Dictionary<string, string> environment,
        BackupOutcome outcome,
        CancellationToken cancellationToken)
    {
        // forget alone is quick; a prune rewrites packs and, like the backup, has no time limit.
        var timeout = retention.Prune ? Timeout.InfiniteTimeSpan : RepositoryTimeout;
        string problem;
        try
        {
            var forget = await ChildProcessRunner.RunAsync(
                new ChildProcessStart(restic, [.. global, .. ForgetArguments(request.JobId, retention, request.UploadLimitKiBPerSecond)], environment, timeout, GracefulStop: StopGracePeriod),
                cancellationToken);
            if (!forget.TimedOut && forget.ExitCode == 0)
            {
                LogForgot(logger, request.JobId, request.RunId, retention.Prune);
                return outcome with { Pruned = retention.Prune };
            }

            LogResticFailed(logger, request.JobId, request.RunId, "forget", forget.TimedOut ? -1 : forget.ExitCode);
            problem = forget.TimedOut ? $"restic forget did not finish within {RepositoryTimeout.TotalMinutes:0} min."
                : Summarize(forget.StandardError, secrets) ?? $"restic forget failed with exit code {forget.ExitCode}.";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            LogForgetCancelled(logger, request.JobId, request.RunId);
            problem = "cancelled.";
        }

        var message = outcome.ErrorMessage is { } earlier ? $"{earlier} The retention failed: {problem}" : RetentionFailedPrefix + problem;
        return outcome with { ErrorMessage = message.Length <= MaxMessageLength ? message : message[..(MaxMessageLength - 1)] + "…" };
    }

    /// <summary>
    /// <c>backup</c> of one database: the job tag and the database tag, the upload limit, the file name in the snapshot,
    /// then <c>--stdin-from-command --</c> and the dump command. restic runs it without a shell and stores what it prints;
    /// a non-zero exit of the dump makes restic fail without a snapshot.
    /// </summary>
    public static List<string> DumpBackupArguments(BackupRequest request, DumpPlan plan, DatabaseCommand command)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(command);
        List<string> arguments = ["backup", "--tag", JobTag(request.JobId), "--tag", plan.Tag, "--stdin-filename", plan.FileName];
        if (request.UploadLimitKiBPerSecond is > 0 and var limit)
        {
            arguments.Add($"--limit-upload={limit.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
        }

        arguments.Add("--stdin-from-command");
        arguments.Add("--");
        arguments.Add(command.Executable);
        arguments.AddRange(command.Arguments);
        return arguments;
    }

    /// <summary>
    /// <c>backup --stdin</c> of one database fed by the agent (06d): the MongoDB dump piped from a client that reads its
    /// password on its input, or the SQLite copy. Same tags, upload limit and file name as <see cref="DumpBackupArguments"/>.
    /// </summary>
    public static List<string> StdinBackupArguments(BackupRequest request, DumpPlan plan)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(plan);
        List<string> arguments = ["backup", "--tag", JobTag(request.JobId), "--tag", plan.Tag, "--stdin-filename", plan.FileName];
        if (request.UploadLimitKiBPerSecond is > 0 and var limit)
        {
            arguments.Add($"--limit-upload={limit.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
        }

        arguments.Add("--stdin");
        return arguments;
    }

    /// <summary>What the backups of one run add up to: the paths first, then each database.</summary>
    private sealed class RunTotals
    {
        public ResticSummary? Paths { get; set; }

        public ResticSummary? LastDump { get; set; }

        public long FilesNew { get; set; }

        public long FilesChanged { get; set; }

        public long FilesUnmodified { get; set; }

        public long DataAdded { get; set; }

        public long FilesProcessed { get; set; }

        public long BytesProcessed { get; set; }

        public double Seconds { get; set; }

        public int Dumps { get; set; }

        /// <summary>A files backup ended with exit code 3 (unreadable files).</summary>
        public bool Incomplete { get; set; }

        /// <summary>The highest error count restic reported while reading files.</summary>
        public long ErrorCount { get; set; }

        public List<string> Warnings { get; } = [];

        public void Add(ResticSummary summary)
        {
            FilesNew += summary.FilesNew;
            FilesChanged += summary.FilesChanged;
            FilesUnmodified += summary.FilesUnmodified;
            DataAdded += summary.DataAddedBytes;
            FilesProcessed += summary.TotalFilesProcessed;
            BytesProcessed += summary.TotalBytesProcessed;
            Seconds += summary.TotalDurationSeconds;
        }

        /// <summary>The snapshot id of the paths when there are any, otherwise the last database's; counts summed.</summary>
        public ResticSummary? Summary() => (Paths ?? LastDump) is { } reference
            ? new ResticSummary(reference.SnapshotId, FilesNew, FilesChanged, FilesUnmodified, DataAdded, FilesProcessed, BytesProcessed, Seconds)
            : null;
    }

    /// <summary>
    /// One snapshot per database (06a-3). The dump's password goes to restic's environment, which restic hands to the
    /// dump command; restic's own secrets are in that environment too, as for a hook (docs/DATABASES.md).
    /// </summary>
    /// <returns>Null on success; otherwise the failure of the run (the snapshots already made stay).</returns>
    private async Task<BackupOutcome?> DumpAsync(
        BackupRequest request,
        DatabaseTarget target,
        JobSecrets secrets,
        string restic,
        List<string> global,
        Dictionary<string, string> environment,
        RunTotals totals,
        CancellationToken cancellationToken)
    {
        secrets.DatabasePasswords.TryGetValue(target.InstanceId, out var storedPassword);
        var planning = await databases!.PlanAsync(target, storedPassword, cancellationToken);
        string Mask(string text) => planning.Secrets.Aggregate(text, (masked, secret) => DatabaseDumper.Mask(masked, secret));
        if (planning.Error is { } error)
        {
            LogDumpFailed(logger, request.JobId, request.RunId, target.InstanceId);
            return Failed(BackupFailure.Dump, Bound(Mask(secrets.Mask(error))));
        }

        if (planning.Skipped > 0)
        {
            totals.Warnings.Add($"Instance {target.InstanceId}: {planning.Skipped} database(s) skipped, their name is not supported.");
        }

        if (planning.Plans.Any(p => p.CopyFile is not null))
        {
            databases.PurgeCopies();
        }

        foreach (var plan in planning.Plans)
        {
            var result = plan.CopyFile is not null ? await RunCopyAsync(request, plan, restic, global, environment, cancellationToken)
                : plan.Command.Input is not null ? await RunPipedDumpAsync(request, plan, restic, global, environment, cancellationToken)
                : await RunDumpAsync(request, plan, plan.Command, restic, global, environment, cancellationToken);
            if (result.Summary is null && plan.Fallback is { } fallback)
            {
                // The roles' passwords need a superuser: without them the roles are still worth keeping.
                result = await RunDumpAsync(request, plan, fallback, restic, global, environment, cancellationToken);
                if (result.Summary is not null)
                {
                    totals.Warnings.Add($"Instance {target.InstanceId}: the roles were saved without their passwords.");
                }
            }

            if (result.Summary is not { } summary)
            {
                LogResticFailed(logger, request.JobId, request.RunId, plan.Command.Input is null && plan.CopyFile is null ? "backup --stdin-from-command" : "backup --stdin", result.Process.ExitCode);
                var detail = Summarize(Mask(result.Process.StandardError), secrets);
                var failure = result.Process.ExitCode is ExitWrongPassword or ExitLockFailed ? BackupFailure.Repository : BackupFailure.Dump;
                return Failed(failure, Bound(Mask(
                    $"The dump of {plan.Database} (instance {target.InstanceId}) failed{(detail is null ? "." : $": {detail}")}")));
            }

            totals.Add(summary);
            totals.LastDump = summary;
            totals.Dumps++;
            LogDumped(logger, request.JobId, request.RunId, target.InstanceId, summary.DataAddedBytes);
        }

        return null;
    }

    private async Task<(ResticSummary? Summary, ChildProcessResult Process)> RunDumpAsync(
        BackupRequest request,
        DumpPlan plan,
        DatabaseCommand command,
        string restic,
        List<string> global,
        Dictionary<string, string> environment,
        CancellationToken cancellationToken)
    {
        var dumpEnvironment = new Dictionary<string, string>(environment, StringComparer.Ordinal);
        foreach (var (name, value) in command.Environment)
        {
            dumpEnvironment[name] = value;
        }

        ResticSummary? summary = null;
        var process = await ChildProcessRunner.RunAsync(
            new ChildProcessStart(
                restic,
                [.. global, .. DumpBackupArguments(request, plan, command)],
                dumpEnvironment,
                Timeout.InfiniteTimeSpan,
                line =>
                {
                    if (ResticOutput.Parse(line) is ResticSummary last)
                    {
                        summary = last;
                    }
                },
                StopGracePeriod),
            cancellationToken);
        return (process.ExitCode == 0 ? summary : null, process);
    }

    /// <summary>
    /// A dump whose client reads its password on its input (MongoDB): the agent pipes it into <c>restic backup --stdin</c>.
    /// The client gets its own environment only, not restic's; when it fails, restic is killed before the end of its
    /// input and makes no snapshot. A failure is reported with the client's error output and a neutral exit code.
    /// </summary>
    private async Task<(ResticSummary? Summary, ChildProcessResult Process)> RunPipedDumpAsync(
        BackupRequest request,
        DumpPlan plan,
        string restic,
        List<string> global,
        Dictionary<string, string> environment,
        CancellationToken cancellationToken)
    {
        ResticSummary? summary = null;
        var command = plan.Command;
        var result = await ChildProcessRunner.PipeAsync(
            new ChildProcessStart(command.Executable, command.Arguments, command.Environment, Timeout.InfiniteTimeSpan, Input: command.Input),
            new ChildProcessStart(
                restic,
                [.. global, .. StdinBackupArguments(request, plan)],
                environment,
                Timeout.InfiniteTimeSpan,
                line =>
                {
                    if (ResticOutput.Parse(line) is ResticSummary last)
                    {
                        summary = last;
                    }
                },
                StopGracePeriod),
            cancellationToken);
        if (result.Producer.ExitCode != 0)
        {
            // The dump's own exit code could be read as restic's (12 is a wrong repository password).
            return (null, result.Producer with { ExitCode = 1 });
        }

        return result.Consumer.ExitCode == 0 && !result.ConsumerKilled ? (summary, result.Consumer) : (null, result.Consumer);
    }

    /// <summary>
    /// SQLite (06d): <c>sqlite3 .backup</c> into the plan's copy file, then the copy fed to <c>restic backup --stdin</c>.
    /// The copy is deleted in a <c>finally</c>, whatever happens (success, failure, cancellation).
    /// </summary>
    private async Task<(ResticSummary? Summary, ChildProcessResult Process)> RunCopyAsync(
        BackupRequest request,
        DumpPlan plan,
        string restic,
        List<string> global,
        Dictionary<string, string> environment,
        CancellationToken cancellationToken)
    {
        var copy = plan.CopyFile!;
        var command = plan.Command;
        try
        {
            databases!.CreateCopy(copy);
            var copied = await ChildProcessRunner.RunAsync(
                new ChildProcessStart(command.Executable, command.Arguments, command.Environment, Timeout.InfiniteTimeSpan),
                cancellationToken);
            if (copied.ExitCode != 0)
            {
                return (null, copied with { ExitCode = 1 });
            }

            ResticSummary? summary = null;
            await using var input = new FileStream(copy, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.SequentialScan);
            var process = await ChildProcessRunner.RunAsync(
                new ChildProcessStart(
                    restic,
                    [.. global, .. StdinBackupArguments(request, plan)],
                    environment,
                    Timeout.InfiniteTimeSpan,
                    line =>
                    {
                        if (ResticOutput.Parse(line) is ResticSummary last)
                        {
                            summary = last;
                        }
                    },
                    StopGracePeriod),
                input,
                cancellationToken);
            return (process.ExitCode == 0 ? summary : null, process);
        }
        catch (IOException e)
        {
            // The copy file could not be made or read: no secret in the message, only its kind.
            return (null, new ChildProcessResult(1, string.Empty, $"The SQLite copy could not be made or read ({e.GetType().Name}).", false));
        }
        finally
        {
            databases!.DeleteCopy(copy);
        }
    }

    private static string Bound(string message) =>
        message.Length <= MaxMessageLength ? message : message[..(MaxMessageLength - 1)] + "…";

    private BackupOutcome RepositoryFailed(BackupRequest request, JobSecrets secrets, ChildProcessResult result, string command)
    {
        if (result.TimedOut)
        {
            LogResticFailed(logger, request.JobId, request.RunId, command, -1);
            return Failed(BackupFailure.Restic, $"restic {command} did not finish within {RepositoryTimeout.TotalMinutes:0} min.");
        }

        LogResticFailed(logger, request.JobId, request.RunId, command, result.ExitCode);
        var detail = Summarize(result.StandardError, secrets);
        return result.ExitCode switch
        {
            ExitWrongPassword => Failed(BackupFailure.Repository, "Wrong repository password."),
            ExitLockFailed => Failed(BackupFailure.Repository, detail ?? "The repository is locked by another process."),
            _ => Failed(BackupFailure.Restic, detail ?? $"restic {command} failed with exit code {result.ExitCode}."),
        };
    }

    private static BackupOutcome Failed(BackupFailure failure, string message) => new(false, failure, null, message);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {JobId}, run {RunId} refused: {Failure}")]
    private static partial void LogRefused(ILogger logger, Guid jobId, Guid runId, BackupFailure failure);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {JobId}, run {RunId}: restic or rclone not found next to the agent")]
    private static partial void LogToolMissing(ILogger logger, Guid jobId, Guid runId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {JobId}, run {RunId}: the server refused the secrets ({StatusCode})")]
    private static partial void LogSecretsRefused(ILogger logger, Guid jobId, Guid runId, StatusCode statusCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {JobId}, run {RunId}: the configuration received was refused")]
    private static partial void LogSecretsInvalid(ILogger logger, Guid jobId, Guid runId);

    [LoggerMessage(Level = LogLevel.Error, Message = "restic could not be started: {Reason}")]
    private static partial void LogResticFailedToStart(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {JobId}, run {RunId}: repository initialized")]
    private static partial void LogInitialized(ILogger logger, Guid jobId, Guid runId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {JobId}, run {RunId}: restic {Command} failed with exit code {ExitCode}")]
    private static partial void LogResticFailed(ILogger logger, Guid jobId, Guid runId, string command, int exitCode);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {JobId}, run {RunId}: retention applied (pruned: {Pruned})")]
    private static partial void LogForgot(ILogger logger, Guid jobId, Guid runId, bool pruned);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {JobId}, run {RunId}: retention cancelled, the snapshot is kept")]
    private static partial void LogForgetCancelled(ILogger logger, Guid jobId, Guid runId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {JobId}, run {RunId}: the dumps of database instance {InstanceId} could not be prepared")]
    private static partial void LogDumpFailed(ILogger logger, Guid jobId, Guid runId, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {JobId}, run {RunId}: a database of instance {InstanceId} backed up, {DataAdded} bytes added")]
    private static partial void LogDumped(ILogger logger, Guid jobId, Guid runId, Guid instanceId, long dataAdded);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {JobId}, run {RunId}: Compose project {Project} backed up, {DataAdded} bytes added")]
    private static partial void LogComposeBackedUp(ILogger logger, Guid jobId, Guid runId, string project, long dataAdded);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {JobId}, run {RunId}: the Compose project {Project} could not be stopped")]
    private static partial void LogStopFailed(ILogger logger, Guid jobId, Guid runId, string project);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {JobId}, run {RunId} backed up (incomplete: {Incomplete}): {FilesNew} new, {FilesChanged} changed, {DataAdded} bytes added")]
    private static partial void LogBackedUp(ILogger logger, Guid jobId, Guid runId, bool incomplete, long filesNew, long filesChanged, long dataAdded);
}
