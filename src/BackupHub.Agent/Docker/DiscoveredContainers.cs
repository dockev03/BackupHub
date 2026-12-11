using System.Text.Json;
using System.Text.Json.Serialization;
using BackupHub.Agent.Identity;
using BackupHub.Contracts.V1;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace BackupHub.Agent.Docker;

/// <summary>A database container found by the last discovery. Never a credential: only whether there are some.</summary>
public sealed record DiscoveredContainer(string Id, string Name, DbEngine Engine, string ComposeProject, uint Port, bool HasCredentials);

/// <summary>
/// The local registry of the database containers found by the last discovery (SECURITY.md S10): the server may only
/// target a container listed here, by its id. Replaced as a whole by each discovery and kept in
/// <c>docker-containers.json</c>, so that a restart of the agent does not forget it.
/// </summary>
public sealed partial class DiscoveredContainers
{
    public const string FileName = "docker-containers.json";

    private const int MaxFileBytes = 1024 * 1024;

    private readonly Lock _gate = new();
    private readonly string? _path;
    private readonly ILogger _logger;
    private Dictionary<string, DiscoveredContainer> _containers = new(StringComparer.Ordinal);

    /// <summary>In memory only (tests).</summary>
    public DiscoveredContainers()
        : this(null, NullLogger<DiscoveredContainers>.Instance)
    {
    }

    public DiscoveredContainers(string? dataDirectory, ILogger<DiscoveredContainers> logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        _path = dataDirectory is null ? null : Path.Combine(dataDirectory, FileName);
        Load();
    }

    public IReadOnlyList<DiscoveredContainer> All
    {
        get
        {
            lock (_gate)
            {
                return [.. _containers.Values.OrderBy(c => c.Name, StringComparer.Ordinal)];
            }
        }
    }

    public DiscoveredContainer? Find(string containerId)
    {
        lock (_gate)
        {
            return _containers.GetValueOrDefault(containerId);
        }
    }

    public void Replace(IEnumerable<DiscoveredContainer> containers)
    {
        ArgumentNullException.ThrowIfNull(containers);
        var next = new Dictionary<string, DiscoveredContainer>(StringComparer.Ordinal);
        foreach (var container in containers.Where(c => DockerNames.IsContainerId(c.Id)))
        {
            next[container.Id] = container;
        }

        lock (_gate)
        {
            _containers = next;
            Save();
        }
    }

    private void Load()
    {
        if (_path is null || !File.Exists(_path))
        {
            return;
        }

        try
        {
            if (new FileInfo(_path).Length > MaxFileBytes)
            {
                throw new InvalidDataException("The registry of discovered containers is too large.");
            }

            var stored = JsonSerializer.Deserialize(File.ReadAllBytes(_path), DiscoveredContainersJson.Default.StoredRegistry);
            foreach (var container in stored?.Containers ?? [])
            {
                // Read back with the same checks as a discovery: a file edited by hand cannot add a target.
                if (DockerNames.IsContainerId(container.Id) && DockerNames.IsContainerName(container.Name)
                    && (container.ComposeProject.Length == 0 || DockerNames.IsComposeProject(container.ComposeProject))
                    && container.Engine != DbEngine.Unspecified)
                {
                    _containers[container.Id] = container;
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            _containers.Clear();
            LogUnreadable(_logger, e);
        }
    }

    private void Save()
    {
        if (_path is null)
        {
            return;
        }

        try
        {
            SecureFiles.WriteAtomically(_path, JsonSerializer.SerializeToUtf8Bytes(
                new StoredRegistry([.. _containers.Values]), DiscoveredContainersJson.Default.StoredRegistry));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Kept in memory: after a restart, a new discovery is needed before a container can be targeted.
            LogStoreFailed(_logger, e);
        }
    }

    internal sealed record StoredRegistry(List<DiscoveredContainer> Containers);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Registry of discovered containers unreadable, starting from an empty one")]
    private static partial void LogUnreadable(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "The registry of discovered containers could not be stored; it is kept in memory")]
    private static partial void LogStoreFailed(ILogger logger, Exception exception);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(DiscoveredContainers.StoredRegistry))]
internal sealed partial class DiscoveredContainersJson : JsonSerializerContext;
