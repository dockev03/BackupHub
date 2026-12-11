using System.Text.Json;
using System.Text.Json.Serialization;
using BackupHub.Agent.Configuration;
using BackupHub.Agent.Identity;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BackupHub.Agent.Docker;

/// <summary>How a stopped phase ended; the work's result is set only when it finished in time.</summary>
/// <param name="Overran">The work went past the longest stop: it was cancelled and the containers started again.</param>
/// <param name="RestartError">Null when every stopped container runs again; otherwise why not (fixed text, no secret).</param>
public sealed record StoppedPhase<T>(T? Result, bool Overran, string? RestartError, int Stopped);

/// <summary>
/// Stops a discovered Compose project while the job backs up its files (F04, SECURITY.md S10). Only the running
/// containers carrying the project's label are stopped (<c>docker stop</c>), and those are started again in a
/// <c>finally</c> (<c>docker start</c>, oldest first) whatever the work does: success, failure, cancellation or the
/// agent stopping. The ids are written to <c>docker-stopped.json</c> before the stop, so that an agent killed meanwhile
/// starts them again when it starts (<see cref="ComposeRecovery"/>). The longest stop is bounded by the job: beyond, the
/// work is cancelled.
/// </summary>
public sealed partial class ComposeStopper(IOptions<AgentOptions> options, DockerCli cli, DiscoveredContainers registry, ILogger<ComposeStopper> logger)
{
    public const string FileName = "docker-stopped.json";

    public const uint MinStopSeconds = 60;

    public const uint MaxStopSeconds = 21600;

    private const int MaxFileBytes = 64 * 1024;

    /// <summary>Between the two attempts of a restart; shorter in tests.</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(5);

    private string MarkerPath => Path.Combine(options.Value.DataDirectory, FileName);

    /// <summary>Why the agent refuses to stop this project, checked before any secret; null when it may.</summary>
    public string? Refusal(string project, uint maxStopSeconds)
    {
        var docker = options.Value.Docker;
        if (!docker.Enabled || !docker.AllowStopContainers)
        {
            return "The job stops a Compose project, but docker.enabled and docker.allowStopContainers are not both set in agent.json.";
        }

        if (!DockerNames.IsComposeProject(project))
        {
            return "The Compose project to stop has an invalid name.";
        }

        if (maxStopSeconds is < MinStopSeconds or > MaxStopSeconds)
        {
            return $"The longest stop of a Compose project is {MinStopSeconds} to {MaxStopSeconds} seconds.";
        }

        return registry.FindProject(project) is null
            ? $"The Compose project {project} is not in the agent's last Docker discovery: run a discovery."
            : null;
    }

    /// <summary>
    /// Stops the project's running containers, runs <paramref name="work"/> with a token cancelled after
    /// <paramref name="maxStop"/> (counted from the stop), then starts them again whatever happens.
    /// </summary>
    /// <exception cref="DockerException">The containers could not be listed or stopped (those stopped are started again).</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled (containers started again).</exception>
    public async Task<StoppedPhase<T>> RunStoppedAsync<T>(
        string project, TimeSpan maxStop, Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(work);
        var ids = await cli.ProjectContainerIdsAsync(project, cancellationToken);
        if (ids.Count == 0)
        {
            LogNothingToStop(logger, project);
            return new StoppedPhase<T>(await work(cancellationToken), false, null, 0);
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(maxStop);
        WriteMarker(new StoppedMarker(project, [.. ids]));
        StoppedPhase<T> phase;
        string? restartError;
        try
        {
            LogStopping(logger, project, ids.Count);
            await cli.StopAsync(ids, limit.Token);
            phase = new StoppedPhase<T>(await work(limit.Token), false, null, ids.Count);
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // The stop or the work went past the limit.
            LogOverran(logger, project, (int)maxStop.TotalSeconds);
            phase = new StoppedPhase<T>(default, true, null, ids.Count);
        }
        finally
        {
            restartError = await StartAgainAsync(project, ids, CancellationToken.None);
        }

        return phase with { RestartError = restartError };
    }

    /// <summary>Starts again the containers of an agent stopped while they were stopped (marker left behind).</summary>
    public async Task RecoverAsync(CancellationToken cancellationToken)
    {
        if (ReadMarker() is not { } marker)
        {
            return;
        }

        LogRecovering(logger, marker.Project, marker.ContainerIds.Count);
        var error = await StartAgainAsync(marker.Project, marker.ContainerIds, cancellationToken);
        if (error is null)
        {
            LogRecovered(logger, marker.Project);
        }
    }

    /// <summary>
    /// <c>docker start</c>, oldest first (ps lists newest first: a project's dependencies were usually created first),
    /// twice at most. Not cancellable by the run: the containers must run again. The marker goes either way, the
    /// failure being in the run and in the journal.
    /// </summary>
    private async Task<string?> StartAgainAsync(string project, IReadOnlyList<string> ids, CancellationToken cancellationToken)
    {
        var ordered = ids.Reverse().ToArray();
        string? error = null;
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            try
            {
                await cli.StartAsync(ordered, cancellationToken);
                error = null;
                break;
            }
            catch (DockerException e)
            {
                error = e.Message;
                LogRestartFailed(logger, project, attempt, e.Message);
            }

            if (attempt == 1)
            {
                await Task.Delay(RetryDelay, cancellationToken);
            }
        }

        if (error is null)
        {
            LogRestarted(logger, project, ordered.Length);
        }

        DeleteMarker();
        return error is null ? null : $"The containers of the Compose project {project} could not be started again: {error}";
    }

    private void WriteMarker(StoppedMarker marker)
    {
        try
        {
            Directory.CreateDirectory(options.Value.DataDirectory);
            SecureFiles.WriteAtomically(MarkerPath, JsonSerializer.SerializeToUtf8Bytes(marker, StoppedMarkerJson.Default.StoppedMarker));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The restart in the finally still happens; only a crash in between would leave them stopped.
            LogMarkerFailed(logger, e);
        }
    }

    private StoppedMarker? ReadMarker()
    {
        var path = MarkerPath;
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            if (new FileInfo(path).Length > MaxFileBytes)
            {
                throw new InvalidDataException("The marker of stopped containers is too large.");
            }

            var marker = JsonSerializer.Deserialize(File.ReadAllBytes(path), StoppedMarkerJson.Default.StoppedMarker);

            // Read back with the same checks: a file edited by hand only starts containers, never anything else.
            if (marker is { Project: not null, ContainerIds: not null } && DockerNames.IsComposeProject(marker.Project)
                && marker.ContainerIds.Count is > 0 and <= 1000 && marker.ContainerIds.All(DockerNames.IsContainerId))
            {
                return marker;
            }

            throw new InvalidDataException("The marker of stopped containers is malformed.");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            LogMarkerUnreadable(logger, e);
            DeleteMarker();
            return null;
        }
    }

    private void DeleteMarker()
    {
        try
        {
            File.Delete(MarkerPath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            LogMarkerFailed(logger, e);
        }
    }

    internal sealed record StoppedMarker(string Project, List<string> ContainerIds);

    [LoggerMessage(Level = LogLevel.Information, Message = "Compose project {Project}: no running container, nothing to stop")]
    private static partial void LogNothingToStop(ILogger logger, string project);

    [LoggerMessage(Level = LogLevel.Information, Message = "Compose project {Project}: stopping {Count} container(s) for the backup")]
    private static partial void LogStopping(ILogger logger, string project, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Compose project {Project}: stopped longer than {Seconds} s, its containers are started again")]
    private static partial void LogOverran(ILogger logger, string project, int seconds);

    [LoggerMessage(Level = LogLevel.Information, Message = "Compose project {Project}: {Count} container(s) started again")]
    private static partial void LogRestarted(ILogger logger, string project, int count);

    [LoggerMessage(Level = LogLevel.Error, Message = "Compose project {Project}: restart attempt {Attempt} failed: {Reason}")]
    private static partial void LogRestartFailed(ILogger logger, string project, int attempt, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Compose project {Project}: the agent stopped while {Count} container(s) were stopped, starting them again")]
    private static partial void LogRecovering(ILogger logger, string project, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Compose project {Project}: containers left stopped by the previous agent run are running again")]
    private static partial void LogRecovered(ILogger logger, string project);

    [LoggerMessage(Level = LogLevel.Error, Message = "The marker of stopped containers could not be written or removed")]
    private static partial void LogMarkerFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "The marker of stopped containers is unreadable: it is removed, check the Compose projects by hand")]
    private static partial void LogMarkerUnreadable(ILogger logger, Exception exception);
}

/// <summary>At the agent's start, before any run: containers a killed agent left stopped are started again (06c).</summary>
public sealed class ComposeRecovery(ComposeStopper stopper) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => stopper.RecoverAsync(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ComposeStopper.StoppedMarker))]
internal sealed partial class StoppedMarkerJson : JsonSerializerContext;
