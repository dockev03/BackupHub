using System.Diagnostics;
using BackupHub.Agent.Configuration;
using BackupHub.Agent.Jobs;
using BackupHub.Agent.Processes;
using BackupHub.Agent.Tools;
using BackupHub.Contracts.V1;
using Grpc.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BackupHub.Agent.Databases;

/// <summary>The end of a restore.</summary>
/// <param name="Message">Why it failed, or a warning on success; never a secret.</param>
/// <param name="Bytes">What the client received from <c>restic dump</c>.</param>
public sealed record DatabaseRestoreOutcome(bool Succeeded, string? Message, long Bytes, TimeSpan Duration)
{
    public static DatabaseRestoreOutcome Failed(string message) => new(false, message, 0, TimeSpan.Zero);
}

/// <summary>
/// Restores one database snapshot into an instance of the agent (06b, F22, docs/DATABASES.md): checks what the agent's
/// own configuration allows before any secret is fetched, then fetches the secrets of this restore
/// (<c>GetRestoreSecrets</c>), lists the target's databases with a fixed query, refuses an existing database unless the
/// server confirmed the overwrite, creates an absent one, and streams <c>restic dump</c> into the engine's client
/// (<see cref="ChildProcessRunner.PipeAsync"/>): no shell, no temporary file, the password in the client's environment only.
/// </summary>
public sealed partial class DatabaseRestorer(
    IOptions<AgentOptions> options,
    ToolVersionDetector tools,
    DatabaseDumper databases,
    ILogger<DatabaseRestorer> logger)
{
    /// <summary>Longest message sent back to the server.</summary>
    public const int MaxMessageLength = BackupExecutor.MaxMessageLength;

    /// <summary>For the listing and the creation; the restore itself has no time limit, only cancellation stops it.</summary>
    public TimeSpan QueryTimeout { get; init; } = DatabaseDumper.DefaultQueryTimeout;

    /// <summary>On cancellation, how long restic has after <c>SIGINT</c> to remove its lock.</summary>
    public TimeSpan StopGracePeriod { get; init; } = BackupExecutor.DefaultStopGracePeriod;

    /// <summary>What the local configuration refuses for this restore; null when it may run. Starts nothing.</summary>
    public string? CheckLocally(DatabaseRestoreRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var target = request.Target;
        if (target.Mode == DbAccessMode.DockerContainer)
        {
            return databases.CheckContainer(target);
        }

        var missing = databases.MissingTools(RestoreCommands.HostTools(target));
        return missing.Length == 0
            ? null
            : $"Restoring into database instance {target.InstanceId} needs {string.Join(", ", missing)} on this host: install the client or set databases.tools in agent.json.";
    }

    /// <exception cref="OperationCanceledException">Cancelled: restic and the client were stopped.</exception>
    public async Task<DatabaseRestoreOutcome> RunAsync(DatabaseRestoreRequest request, IRestoreSecretsClient secretsClient, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(secretsClient);
        var target = request.Target;

        // Before any secret is fetched: a refusal costs nothing and reveals nothing.
        if (CheckLocally(request) is { } refused)
        {
            LogRefused(logger, request.RestoreId);
            return DatabaseRestoreOutcome.Failed(Bound(refused));
        }

        var restic = tools.PathOf(AgentTool.Restic);
        var rclone = tools.PathOf(AgentTool.Rclone);
        if (!File.Exists(restic) || !File.Exists(rclone))
        {
            return DatabaseRestoreOutcome.Failed("restic or rclone is not installed next to the agent.");
        }

        if (ResticRequirement.Refusal(tools.LastResticVersion) is { } tooOld)
        {
            return DatabaseRestoreOutcome.Failed(tooOld);
        }

        JobSecrets? secrets;
        try
        {
            secrets = JobSecrets.TryCreate(await secretsClient.GetAsync(request.RestoreId, cancellationToken));
        }
        catch (RpcException e) when (!cancellationToken.IsCancellationRequested)
        {
            LogSecretsRefused(logger, request.RestoreId, e.StatusCode);
            return DatabaseRestoreOutcome.Failed(e.StatusCode == StatusCode.Unavailable
                ? "The server is unreachable: the restore secrets are not available."
                : $"The server did not hand over the restore secrets ({e.StatusCode}).");
        }

        // Only the target's password may come with a restore.
        if (secrets is null || secrets.DatabasePasswords.Keys.Any(id => id != target.InstanceId))
        {
            return DatabaseRestoreOutcome.Failed("The server sent a restore configuration the agent does not accept.");
        }

        var stored = secrets.DatabasePasswords.GetValueOrDefault(target.InstanceId);
        var resolved = await databases.ResolveCredentialsAsync(target, stored, cancellationToken);
        if (resolved.Credentials is not { } credentials)
        {
            return DatabaseRestoreOutcome.Failed(Bound(resolved.Error ?? "The credentials of the target instance are not available."));
        }

        string Mask(string text) => DatabaseDumper.Mask(secrets.Mask(text), credentials.Password);

        var started = Stopwatch.GetTimestamp();
        var existing = await ListAsync(request, credentials, Mask, cancellationToken);
        if (existing.Error is not null)
        {
            return DatabaseRestoreOutcome.Failed(Bound(existing.Error));
        }

        var exists = existing.Names!.Contains(request.TargetDatabase);
        if (exists && !request.Overwrite)
        {
            return DatabaseRestoreOutcome.Failed(Bound(
                $"The database {request.TargetDatabase} already exists on instance {target.InstanceId}: choose another name, or confirm the overwrite."));
        }

        if (!exists && RestoreCommands.CreatesDatabase(target.Engine) && await CreateAsync(request, credentials, Mask, cancellationToken) is { } createError)
        {
            return DatabaseRestoreOutcome.Failed(Bound(createError));
        }

        var restoreTool = RestoreCommands.RestoreTool(target.Engine);
        var client = DumpCommands.Command(
            target, restoreTool, RestoreCommands.RestoreArguments(request, credentials), credentials.Password, databases.Executable(target, restoreTool), readsInput: true);
        var environment = BackupExecutor.BuildEnvironment(secrets, options.Value.DataDirectory);
        Directory.CreateDirectory(environment["TMPDIR"]);
        Directory.CreateDirectory(environment["RESTIC_CACHE_DIR"]);
        Directory.CreateDirectory(environment["RCLONE_CACHE_DIR"]);
        LogRestoring(logger, request.RestoreId, target.InstanceId, exists);
        ChildProcessPipeResult result;
        try
        {
            result = await ChildProcessRunner.PipeAsync(
                new ChildProcessStart(restic!, RestoreCommands.ResticDumpArguments(request, secrets.Repository, rclone!), environment, Timeout.InfiniteTimeSpan, GracefulStop: StopGracePeriod),
                new ChildProcessStart(client.Executable, client.Arguments, client.Environment, Timeout.InfiniteTimeSpan, Input: client.Input),
                cancellationToken);
        }
        catch (ChildProcessStartException)
        {
            return DatabaseRestoreOutcome.Failed("restic or the database client could not be started.");
        }

        var duration = Stopwatch.GetElapsedTime(started);
        var created = exists ? string.Empty : $" The database {request.TargetDatabase} was created by this restore and may be incomplete.";
        if (result.Producer.ExitCode != 0)
        {
            var detail = DatabaseDumper.LastLine(Mask(result.Producer.StandardError));
            LogFailed(logger, request.RestoreId, "restic", result.Producer.ExitCode);
            return new DatabaseRestoreOutcome(false, Bound($"restic could not read the snapshot{(detail is null ? "." : $": {detail}")}{created}"), result.BytesCopied, duration);
        }

        if (result.Consumer.ExitCode != 0 || result.ConsumerKilled)
        {
            var detail = DatabaseDumper.LastLine(Mask(result.Consumer.StandardError));
            LogFailed(logger, request.RestoreId, DatabaseTools.Name(restoreTool), result.Consumer.ExitCode);
            var rolledBack = target.Engine == DbEngine.Postgresql ? " pg_restore ran in one transaction: nothing of it was kept." : string.Empty;
            return new DatabaseRestoreOutcome(
                false, Bound($"{DatabaseTools.Name(restoreTool)} failed{(detail is null ? "." : $": {detail}")}{rolledBack}{created}"), result.BytesCopied, duration);
        }

        LogRestored(logger, request.RestoreId, result.BytesCopied);
        return new DatabaseRestoreOutcome(true, null, result.BytesCopied, duration);
    }

    /// <summary>Every database of the target, by the fixed listing query; the system ones included (they may be a target name too).</summary>
    private async Task<(HashSet<string>? Names, string? Error)> ListAsync(
        DatabaseRestoreRequest request, DatabaseCredentials credentials, Func<string, string> mask, CancellationToken cancellationToken)
    {
        var target = request.Target;
        var tool = DumpCommands.ListTool(target.Engine);
        var command = DumpCommands.Command(target, tool, DumpCommands.ListArguments(target, credentials), credentials.Password, databases.Executable(target, tool));
        var names = new HashSet<string>(StringComparer.Ordinal);
        var result = await RunQueryAsync(command, line =>
        {
            var name = line.Trim();
            if (name.Length > 0)
            {
                names.Add(name);
            }
        }, cancellationToken);
        if (result is null)
        {
            return (null, $"The client listing the databases of instance {target.InstanceId} could not be started.");
        }

        if (result.TimedOut || result.ExitCode != 0)
        {
            var detail = DatabaseDumper.LastLine(mask(result.StandardError));
            return (null, result.TimedOut
                ? $"The databases of instance {target.InstanceId} could not be listed within {QueryTimeout.TotalSeconds:0} s."
                : $"The databases of instance {target.InstanceId} could not be listed{(detail is null ? "." : $": {detail}")}");
        }

        return (names, null);
    }

    /// <returns>Null once the database exists; the reason otherwise.</returns>
    private async Task<string?> CreateAsync(DatabaseRestoreRequest request, DatabaseCredentials credentials, Func<string, string> mask, CancellationToken cancellationToken)
    {
        var target = request.Target;
        var tool = DumpCommands.ListTool(target.Engine);
        var command = DumpCommands.Command(target, tool, RestoreCommands.CreateArguments(target, credentials, request.TargetDatabase), credentials.Password, databases.Executable(target, tool));
        var result = await RunQueryAsync(command, null, cancellationToken);
        if (result is null)
        {
            return $"The client creating the database on instance {target.InstanceId} could not be started.";
        }

        if (result.TimedOut || result.ExitCode != 0)
        {
            var detail = DatabaseDumper.LastLine(mask(result.StandardError));
            return $"The database {request.TargetDatabase} could not be created on instance {target.InstanceId}{(detail is null ? "." : $": {detail}")}";
        }

        LogCreated(logger, request.RestoreId, target.InstanceId);
        return null;
    }

    private async Task<ChildProcessResult?> RunQueryAsync(DatabaseCommand command, Action<string>? onLine, CancellationToken cancellationToken)
    {
        try
        {
            return await ChildProcessRunner.RunAsync(new ChildProcessStart(command.Executable, command.Arguments, command.Environment, QueryTimeout, onLine, Input: command.Input), cancellationToken);
        }
        catch (ChildProcessStartException)
        {
            return null;
        }
    }

    private static string Bound(string message) =>
        message.Length <= MaxMessageLength ? message : message[..(MaxMessageLength - 1)] + "…";

    [LoggerMessage(Level = LogLevel.Information, Message = "Restore {RestoreId} refused by the local configuration")]
    private static partial void LogRefused(ILogger logger, Guid restoreId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Restore {RestoreId}: the server refused the secrets ({Status})")]
    private static partial void LogSecretsRefused(ILogger logger, Guid restoreId, StatusCode status);

    [LoggerMessage(Level = LogLevel.Information, Message = "Restore {RestoreId}: database created on instance {InstanceId}")]
    private static partial void LogCreated(ILogger logger, Guid restoreId, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Restore {RestoreId} into instance {InstanceId} started (over an existing database: {Overwrite})")]
    private static partial void LogRestoring(ILogger logger, Guid restoreId, Guid instanceId, bool overwrite);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Restore {RestoreId}: {Tool} failed with exit code {ExitCode}")]
    private static partial void LogFailed(ILogger logger, Guid restoreId, string tool, int exitCode);

    [LoggerMessage(Level = LogLevel.Information, Message = "Restore {RestoreId} done ({Bytes} bytes)")]
    private static partial void LogRestored(ILogger logger, Guid restoreId, long bytes);
}
