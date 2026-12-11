using System.Text.Json;
using BackupHub.Agent.Configuration;
using BackupHub.Contracts.V1;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BackupHub.Agent.Docker;

/// <summary>
/// Answers <c>DiscoverDocker</c> (F02): the running containers of known database engines and the Compose projects,
/// from <c>docker ps</c> and <c>docker inspect</c> only. Refused with <c>ERROR_DISABLED</c> before anything runs unless
/// <c>docker.enabled</c> is set locally (SECURITY.md S10). The registry of discovered containers is replaced by each
/// successful discovery. Never reads the value of a container's environment variable (S9).
/// </summary>
public sealed partial class DockerDiscoverer(
    IOptions<AgentOptions> options,
    DockerCli cli,
    DiscoveredContainers registry,
    ILogger<DockerDiscoverer> logger) : IDisposable
{
    /// <summary>Running containers inspected at most; beyond, the result says it is truncated.</summary>
    public const int MaxInspectedContainers = 500;

    public const int MaxDatabaseContainers = 200;

    public const int MaxComposeProjects = 100;

    private const int MaxVersionLength = 64;

    private readonly SemaphoreSlim _single = new(1, 1);

    public bool Enabled => options.Value.Docker.Enabled;

    public async Task DiscoverAsync(CommandResponse response, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (!Enabled)
        {
            Fail(response, ResponseStatus.ErrorDisabled, "The Docker integration is disabled in the agent's configuration.");
            return;
        }

        if (!await _single.WaitAsync(0, cancellationToken))
        {
            Fail(response, ResponseStatus.ErrorBusy, "A Docker discovery is already in progress.");
            return;
        }

        try
        {
            var result = await DiscoverAsync(cancellationToken);
            response.Status = ResponseStatus.Ok;
            response.DockerDiscovery = result;
            LogDiscovered(logger, result.Containers.Count, result.Projects.Count);
        }
        catch (DockerException e)
        {
            LogDockerFailed(logger, e.Message);
            Fail(response, ResponseStatus.ErrorInternal, e.Message);
        }
        finally
        {
            _single.Release();
        }
    }

    public void Dispose() => _single.Dispose();

    private async Task<DockerDiscoveryResult> DiscoverAsync(CancellationToken cancellationToken)
    {
        var version = await cli.ServerVersionAsync(cancellationToken);
        var ids = (await cli.RunningContainerIdsAsync(cancellationToken)).Select(l => l.Trim()).Where(DockerNames.IsContainerId).Distinct(StringComparer.Ordinal).ToList();
        var result = new DockerDiscoveryResult
        {
            DockerVersion = version.Length <= MaxVersionLength && !version.Any(char.IsControl) ? version : string.Empty,
            Truncated = ids.Count > MaxInspectedContainers,
        };

        var lines = await cli.InspectAsync([.. ids.Take(MaxInspectedContainers)], cancellationToken);
        var containers = new List<(InspectedContainer Container, DbEngine Engine, string Version)>();
        var skipped = 0;
        foreach (var line in lines)
        {
            if (Parse(line) is not { } container)
            {
                skipped++;
                continue;
            }

            var (engine, engineVersion) = DockerEngines.Detect(container.Image);
            containers.Add((container, engine, engineVersion));
        }

        if (skipped > 0)
        {
            LogSkipped(logger, skipped);
        }

        var databases = containers
            .Where(c => c.Engine != DbEngine.Unspecified)
            .OrderBy(c => c.Container.Name, StringComparer.Ordinal)
            .ToList();
        result.Truncated |= databases.Count > MaxDatabaseContainers;
        foreach (var (container, engine, engineVersion) in databases.Take(MaxDatabaseContainers))
        {
            result.Containers.Add(new DockerDatabaseContainer
            {
                ContainerId = container.Id,
                Name = container.Name,
                Image = container.Image,
                Engine = engine,
                EngineVersion = engineVersion,
                ComposeProject = container.ComposeProject,
                Port = DockerEngines.Port(engine, container.ExposedPorts),
                HasCredentials = DockerEngines.HasCredentials(engine, container.VariableNames),
            });
        }

        var projects = containers
            .Where(c => c.Container.ComposeProject.Length > 0)
            .GroupBy(c => c.Container.ComposeProject, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .ToList();
        result.Truncated |= projects.Count > MaxComposeProjects;
        foreach (var project in projects.Take(MaxComposeProjects))
        {
            // The containers of one project normally agree; the first valid one, by name, is kept.
            var workingDir = project.Select(c => c.Container.WorkingDir).Order(StringComparer.Ordinal).FirstOrDefault(d => d.Length > 0) ?? string.Empty;
            result.Projects.Add(new DockerComposeProject { Name = project.Key, WorkingDir = workingDir, RunningContainers = (uint)project.Count() });
        }

        registry.Replace(
            result.Containers.Select(c => new DiscoveredContainer(c.ContainerId, c.Name, c.Engine, c.ComposeProject, c.Port, c.HasCredentials)),
            result.Projects.Select(p => new DiscoveredProject(p.Name, p.WorkingDir)));
        return result;
    }

    /// <summary>One line of <see cref="DockerCli.InspectFormat"/>; null when anything in it is not what the agent accepts.</summary>
    public static InspectedContainer? Parse(string line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var items = document.RootElement;
            if (items.ValueKind != JsonValueKind.Array || items.GetArrayLength() != 7)
            {
                return null;
            }

            var id = StringOrNull(items[0]);
            var name = StringOrNull(items[1]) is { } rawName && rawName.StartsWith('/') ? rawName[1..] : null;
            var image = StringOrNull(items[2]);
            var project = StringOrNull(items[3]) ?? string.Empty;
            var workingDir = StringOrNull(items[4]) ?? string.Empty;
            if (!DockerNames.IsContainerId(id) || !DockerNames.IsContainerName(name) || !DockerNames.IsImage(image)
                || (project.Length > 0 && !DockerNames.IsComposeProject(project)))
            {
                return null;
            }

            var ports = items[5].ValueKind == JsonValueKind.Object
                ? items[5].EnumerateObject().Select(p => p.Name).ToList()
                : [];
            var variables = new HashSet<string>(StringComparer.Ordinal);
            if (items[6].ValueKind == JsonValueKind.Array)
            {
                foreach (var variable in items[6].EnumerateArray())
                {
                    // Names only; whatever follows an '=' is dropped even if a CLI ever printed it.
                    if (StringOrNull(variable) is { } entry)
                    {
                        var equals = entry.IndexOf('=', StringComparison.Ordinal);
                        variables.Add(equals < 0 ? entry : entry[..equals]);
                    }
                }
            }

            return new InspectedContainer(
                id!, name!, image!, project, DockerNames.IsWorkingDir(workingDir) ? workingDir : string.Empty, ports, variables);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? StringOrNull(JsonElement element) => element.ValueKind == JsonValueKind.String ? element.GetString() : null;

    private static void Fail(CommandResponse response, ResponseStatus status, string message)
    {
        response.ClearResult();
        response.Status = status;
        response.Message = message;
    }

    public sealed record InspectedContainer(
        string Id, string Name, string Image, string ComposeProject, string WorkingDir, IReadOnlyList<string> ExposedPorts, IReadOnlySet<string> VariableNames);

    [LoggerMessage(Level = LogLevel.Information, Message = "Docker discovery: {Containers} database containers, {Projects} Compose projects")]
    private static partial void LogDiscovered(ILogger logger, int containers, int projects);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Docker discovery: {Skipped} containers left out (unexpected id, name, image or label)")]
    private static partial void LogSkipped(ILogger logger, int skipped);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Docker discovery failed: {Reason}")]
    private static partial void LogDockerFailed(ILogger logger, string reason);
}
