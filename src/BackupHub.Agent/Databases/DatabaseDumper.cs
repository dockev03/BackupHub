using BackupHub.Agent.Configuration;
using BackupHub.Agent.Docker;
using BackupHub.Agent.Processes;
using BackupHub.Contracts.V1;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BackupHub.Agent.Databases;

/// <summary>One snapshot to make: a database (or the PostgreSQL roles) and the command that reads it.</summary>
/// <param name="Database">The database, <see cref="DumpCommands.GlobalsName"/>, or the single name of an engine saved whole.</param>
/// <param name="Fallback">For the roles: the same dump without the passwords, tried when the user cannot read them.</param>
/// <param name="CopyFile">
/// SQLite (06d): the agent's file <see cref="Command"/> copies the database into, then fed to <c>restic backup --stdin</c>
/// and deleted. The only dump written to disk (docs/DATABASES.md).
/// </param>
public sealed record DumpPlan(DatabaseTarget Target, string Database, DatabaseCommand Command, DatabaseCommand? Fallback = null, string? CopyFile = null)
{
    public string Tag => DumpCommands.DatabaseTag(Target.InstanceId, Database);

    public string FileName => DumpCommands.FileName(Target, Database);
}

/// <param name="Plans">In order: the PostgreSQL roles first, then each database.</param>
/// <param name="Skipped">Databases listed but left out: their name could not be passed safely.</param>
/// <param name="Secrets">The passwords in use, to mask them in any message.</param>
public sealed record DumpPlanning(IReadOnlyList<DumpPlan> Plans, int Skipped, IReadOnlyList<string> Secrets, string? Error = null);

/// <summary>
/// Prepares the dumps of a database source (F01, docs/DATABASES.md): checks what the agent's own configuration allows
/// before any secret is fetched (Docker integration and <c>docker.allowExec</c>, container in the local registry with
/// the same engine, clients present on the host), then resolves the credentials (stored password, or read in the
/// container), lists the databases when the source names none, and builds one command per database. restic runs
/// them (<c>--stdin-from-command</c>), or the agent pipes them into <c>restic backup --stdin</c> when the client reads
/// its password on its input (MongoDB): nothing is written to disk. SQLite alone goes through a copy file of the agent,
/// readable by its account only and deleted after each run (<see cref="CopyDirectory"/>).
/// </summary>
public sealed partial class DatabaseDumper(
    IOptions<AgentOptions> options,
    DockerCli docker,
    DiscoveredContainers registry,
    DatabaseTools tools,
    ILogger<DatabaseDumper> logger)
{
    /// <summary>For listing the databases or reading a container's variables; the dumps themselves have no time limit.</summary>
    public static readonly TimeSpan DefaultQueryTimeout = TimeSpan.FromSeconds(60);

    public TimeSpan QueryTimeout { get; init; } = DefaultQueryTimeout;

    /// <summary>Where the SQLite copies are made: <c>&lt;data&gt;/dumps</c>, inside the data directory (never browsable, never backed up).</summary>
    public string CopyDirectory => Path.Combine(options.Value.DataDirectory, "dumps");

    /// <summary>
    /// Creates an empty copy file readable by the agent's account only (<c>0600</c>, in a <c>0700</c> folder), for
    /// <c>sqlite3 .backup</c> to fill. The caller deletes it (<see cref="DeleteCopy"/>) in a <c>finally</c>.
    /// </summary>
    public void CreateCopy(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(CopyDirectory);
        }
        else
        {
            Directory.CreateDirectory(CopyDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var file = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            file.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using var created = new FileStream(path, file);
    }

    /// <summary>Deletes a copy; a failure is logged, never thrown (the next run or start purges it).</summary>
    public void DeleteCopy(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            LogCopyNotDeleted(logger, e.GetType().Name);
        }
    }

    /// <summary>
    /// Deletes every copy left by a run the agent could not finish (killed, host restarted): at start, and before each
    /// SQLite backup (one run at a time, so none is in use then).
    /// </summary>
    public int PurgeCopies()
    {
        if (!Directory.Exists(CopyDirectory))
        {
            return 0;
        }

        var purged = 0;
        foreach (var file in Directory.EnumerateFiles(CopyDirectory, "sqlite-*"))
        {
            DeleteCopy(file);
            purged++;
        }

        if (purged > 0)
        {
            LogCopiesPurged(logger, purged);
        }

        return purged;
    }

    /// <summary>What the local configuration refuses for this target; null when it may run. Starts nothing.</summary>
    public string? CheckLocally(DatabaseTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.Mode == DbAccessMode.DockerContainer)
        {
            return CheckContainer(target);
        }

        var missing = MissingTools(DumpCommands.HostTools(target));
        return missing.Length == 0
            ? null
            : $"The database instance {target.InstanceId} needs {string.Join(", ", missing)} on this host: install the client or set databases.tools in agent.json.";
    }

    /// <summary>The snapshots to make for a target whose local checks passed.</summary>
    /// <param name="storedPassword">The password sent by the server for this instance, if it stores one.</param>
    public async Task<DumpPlanning> PlanAsync(DatabaseTarget target, string? storedPassword, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        var resolved = await ResolveCredentialsAsync(target, storedPassword, cancellationToken);
        if (resolved.Credentials is not { } credentials)
        {
            return new DumpPlanning([], 0, [], resolved.Error);
        }

        IReadOnlyList<string> secrets = credentials.Password is { } password ? [password] : [];
        if (target.Engine == DbEngine.Sqlite)
        {
            var copy = Path.Combine(CopyDirectory, $"sqlite-{Guid.NewGuid():N}.db");
            var command = DumpCommands.Command(target, DatabaseTool.Sqlite3, DumpCommands.SqliteBackupArguments(target, copy), null, Executable(target, DatabaseTool.Sqlite3));
            return new DumpPlanning([new DumpPlan(target, DatabaseTarget.WholeName(target.Engine), command, CopyFile: copy)], 0, secrets);
        }

        var databases = target.NamedDatabases;
        var skipped = 0;
        if (databases.Count == 0)
        {
            var listed = await ListAsync(target, credentials, cancellationToken);
            if (listed.Error is not null)
            {
                return new DumpPlanning([], 0, secrets, listed.Error);
            }

            databases = listed.Names;
            skipped = listed.Skipped;
        }

        var plans = new List<DumpPlan>(databases.Count + 1);
        if (target.Engine == DbEngine.Postgresql)
        {
            var globalsTool = Executable(target, DatabaseTool.PgDumpAll);
            plans.Add(new DumpPlan(
                target,
                DumpCommands.GlobalsName,
                DumpCommands.Command(target, DatabaseTool.PgDumpAll, DumpCommands.GlobalsArguments(target, credentials, withoutPasswords: false), credentials.Password, globalsTool),
                DumpCommands.Command(target, DatabaseTool.PgDumpAll, DumpCommands.GlobalsArguments(target, credentials, withoutPasswords: true), credentials.Password, globalsTool)));
        }

        var dumpTool = DumpCommands.DumpTool(target.Engine);
        var dumpExecutable = Executable(target, dumpTool);
        foreach (var database in databases)
        {
            plans.Add(new DumpPlan(target, database, DumpCommands.Command(target, dumpTool, DumpCommands.DumpArguments(target, credentials, database), credentials.Password, dumpExecutable)));
        }

        if (skipped > 0)
        {
            LogSkipped(logger, target.InstanceId, skipped);
        }

        return new DumpPlanning(plans, skipped, secrets);
    }

    /// <summary>
    /// The user and password to connect with: read in the container, or the user typed on the instance (else the
    /// engine's administrator) with the stored password. Null credentials with an error when they cannot be had.
    /// </summary>
    public async Task<(DatabaseCredentials? Credentials, string? Error)> ResolveCredentialsAsync(DatabaseTarget target, string? storedPassword, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.CredentialsFromContainer)
        {
            return await ReadContainerCredentialsAsync(target, cancellationToken);
        }

        if (target.HasPassword && storedPassword is null)
        {
            return (null, $"The server did not send the password of database instance {target.InstanceId}.");
        }

        return (new DatabaseCredentials(target.Username ?? DumpCommands.DefaultUser(target.Engine), target.HasPassword ? storedPassword : null), null);
    }

    /// <summary>What the local configuration refuses for a target in a container; null when docker exec may run there. Starts nothing.</summary>
    public string? CheckContainer(DatabaseTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        var settings = options.Value.Docker;
        if (!settings.Enabled || !settings.AllowExec)
        {
            return $"The database instance {target.InstanceId} is in a container, but docker.enabled and docker.allowExec are not both set in agent.json.";
        }

        var container = registry.Find(target.ContainerId!);
        if (container is null)
        {
            return $"The container of database instance {target.InstanceId} is not in the agent's last Docker discovery: run a discovery.";
        }

        if (container.Engine != target.Engine)
        {
            return $"The container of database instance {target.InstanceId} runs another engine than the instance says.";
        }

        return docker.ExecutablePath() is null ? "The docker command line was not found: set docker.path in agent.json." : null;
    }

    /// <summary>The docker CLI in a container, the client on the host otherwise; both checked beforehand.</summary>
    public string Executable(DatabaseTarget target, DatabaseTool tool) =>
        (target.Mode == DbAccessMode.DockerContainer ? docker.ExecutablePath() : tools.PathOf(tool))
        ?? throw new InvalidOperationException("A client checked by CheckLocally is gone.");

    /// <summary>The clients missing on the host among <paramref name="needed"/>, by name.</summary>
    public string[] MissingTools(IEnumerable<DatabaseTool> needed) =>
        needed.Distinct().Where(tool => tools.PathOf(tool) is null).Select(DatabaseTools.Name).ToArray();

    private async Task<(DatabaseCredentials? Credentials, string? Error)> ReadContainerCredentialsAsync(DatabaseTarget target, CancellationToken cancellationToken)
    {
        IReadOnlyList<string> lines;
        try
        {
            lines = await docker.InspectVariablesAsync(target.ContainerId!, ContainerCredentials.InspectFormat(target.Engine), cancellationToken);
        }
        catch (DockerException e)
        {
            return (null, $"The credentials of database instance {target.InstanceId} could not be read in its container: {e.Message}");
        }

        var values = ContainerCredentials.ParseVariables(target.Engine, lines);
        var credentials = ContainerCredentials.Choose(target.Engine, values, target.Username, out var error);
        return credentials is null ? (null, $"Database instance {target.InstanceId}: {error}") : (credentials, null);
    }

    private async Task<(IReadOnlyList<string> Names, int Skipped, string? Error)> ListAsync(DatabaseTarget target, DatabaseCredentials credentials, CancellationToken cancellationToken)
    {
        var tool = DumpCommands.ListTool(target.Engine);
        var command = DumpCommands.Command(target, tool, DumpCommands.ListArguments(target, credentials), credentials.Password, Executable(target, tool));
        var lines = new List<string>();
        ChildProcessResult result;
        try
        {
            result = await ChildProcessRunner.RunAsync(
                new ChildProcessStart(command.Executable, command.Arguments, command.Environment, QueryTimeout, line => lines.Add(line), Input: command.Input),
                cancellationToken);
        }
        catch (ChildProcessStartException)
        {
            return ([], 0, $"The client listing the databases of instance {target.InstanceId} could not be started.");
        }

        if (result.TimedOut || result.ExitCode != 0)
        {
            var detail = LastLine(Mask(result.StandardError, credentials.Password));
            LogListFailed(logger, target.InstanceId, result.TimedOut ? -1 : result.ExitCode);
            return ([], 0, result.TimedOut
                ? $"The databases of instance {target.InstanceId} could not be listed within {QueryTimeout.TotalSeconds:0} s."
                : $"The databases of instance {target.InstanceId} could not be listed{(detail is null ? "." : $": {detail}")}");
        }

        var names = DumpCommands.SelectListed(target.Engine, lines, out var skipped);
        return names.Count == 0 && skipped == 0
            ? ([], 0, $"Database instance {target.InstanceId} has no database to back up.")
            : (names, skipped, null);
    }

    /// <summary>Replaces a password found in a tool's output by <c>***</c>.</summary>
    public static string Mask(string text, string? password)
    {
        ArgumentNullException.ThrowIfNull(text);
        return string.IsNullOrEmpty(password) ? text : text.Replace(password, "***", StringComparison.Ordinal);
    }

    /// <summary>The last non-empty line of a tool's error output, bounded; null when there is none.</summary>
    public static string? LastLine(string text)
    {
        var line = text.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0);
        return line is null ? null : line.Length <= 300 ? line : line[..299] + "…";
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Database instance {InstanceId}: {Skipped} database(s) skipped, their name cannot be passed safely")]
    private static partial void LogSkipped(ILogger logger, Guid instanceId, int skipped);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A SQLite copy could not be deleted ({Error}): the next run or start purges it")]
    private static partial void LogCopyNotDeleted(ILogger logger, string error);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Count} SQLite copy file(s) left by an earlier run deleted")]
    private static partial void LogCopiesPurged(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Database instance {InstanceId}: listing the databases failed with exit code {ExitCode}")]
    private static partial void LogListFailed(ILogger logger, Guid instanceId, int exitCode);
}
