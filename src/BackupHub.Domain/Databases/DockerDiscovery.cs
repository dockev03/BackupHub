using System.Text.RegularExpressions;

namespace BackupHub.Domain.Databases;

/// <summary>The database engines the platform knows (docs/DATABASES.md). SQL Server is postponed after v1.</summary>
public enum DatabaseEngine
{
    MariaDb,
    MySql,
    PostgreSql,
    MongoDb,
    Redis,

    /// <summary>A database file on the agent's host (06d): never discovered, always <see cref="DatabaseAccessMode.Local"/>.</summary>
    Sqlite,
}

/// <summary>
/// A running container of a known engine, as an agent found it (F02). <c>HasCredentials</c> only says whether the
/// container's environment names a usable password variable: never its value (SECURITY.md S9).
/// </summary>
public sealed record DockerDatabaseContainer(
    string ContainerId,
    string Name,
    string Image,
    DatabaseEngine Engine,
    string? EngineVersion,
    string? ComposeProject,
    int Port,
    bool HasCredentials);

/// <summary>A Compose project with running containers, and the folder it was started from when its labels say so.</summary>
public sealed record DockerComposeProject(string Name, string? WorkingDir, int RunningContainers);

/// <summary>
/// The last Docker discovery of an agent (F02, DATA-MODEL.md): one row per agent, replaced by each discovery. The
/// figures come from an agent, so they are checked again here: the bounds and forms of PROTOCOL.md.
/// </summary>
public sealed partial class DockerDiscovery
{
    public const int MaxContainers = 200;

    public const int MaxProjects = 100;

    public const int MaxVersionLength = 64;

    public const int MaxWorkingDirLength = 4096;

    private DockerDiscovery()
    {
    }

    public Guid AgentId { get; private init; }

    public Guid TenantId { get; private init; }

    public DateTimeOffset CollectedAt { get; private set; }

    /// <summary>Version of the Docker daemon; empty when the agent could not read it.</summary>
    public string DockerVersion { get; private set; } = string.Empty;

    /// <summary>The agent left containers or projects out (more than it inspects or reports).</summary>
    public bool Truncated { get; private set; }

    public IReadOnlyList<DockerDatabaseContainer> Containers { get; private set; } = [];

    public IReadOnlyList<DockerComposeProject> Projects { get; private set; } = [];

    /// <summary>A new discovery of an agent; null when anything in it breaks the protocol's rules (a faulty agent).</summary>
    public static DockerDiscovery? TryCreate(
        Guid agentId,
        Guid tenantId,
        DateTimeOffset collectedAt,
        string dockerVersion,
        bool truncated,
        IReadOnlyList<DockerDatabaseContainer> containers,
        IReadOnlyList<DockerComposeProject> projects)
    {
        if (!IsValid(dockerVersion, containers, projects))
        {
            return null;
        }

        return new DockerDiscovery
        {
            AgentId = agentId,
            TenantId = tenantId,
            CollectedAt = collectedAt.ToUniversalTime(),
            DockerVersion = dockerVersion,
            Truncated = truncated,
            Containers = [.. containers],
            Projects = [.. projects],
        };
    }

    /// <summary>Replaces this agent's discovery by a newer one, already checked by <see cref="TryCreate"/>.</summary>
    public void ReplaceWith(DockerDiscovery newer)
    {
        ArgumentNullException.ThrowIfNull(newer);
        if (newer.AgentId != AgentId || newer.TenantId != TenantId)
        {
            throw new ArgumentException("Another agent's discovery.", nameof(newer));
        }

        CollectedAt = newer.CollectedAt;
        DockerVersion = newer.DockerVersion;
        Truncated = newer.Truncated;
        Containers = newer.Containers;
        Projects = newer.Projects;
    }

    /// <summary>The bounds and forms an agent must respect; the agent applies the same rules before reporting.</summary>
    public static bool IsValid(string dockerVersion, IReadOnlyList<DockerDatabaseContainer> containers, IReadOnlyList<DockerComposeProject> projects)
    {
        ArgumentNullException.ThrowIfNull(dockerVersion);
        ArgumentNullException.ThrowIfNull(containers);
        ArgumentNullException.ThrowIfNull(projects);
        return dockerVersion.Length <= MaxVersionLength && !dockerVersion.Any(char.IsControl)
            && containers.Count <= MaxContainers
            && projects.Count <= MaxProjects
            && containers.Select(c => c.ContainerId).Distinct(StringComparer.Ordinal).Count() == containers.Count
            && projects.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() == projects.Count
            && containers.All(IsValid)
            && projects.All(IsValid);
    }

    private static bool IsValid(DockerDatabaseContainer container) =>
        container.ContainerId is not null && ContainerId().IsMatch(container.ContainerId)
        && container.Name is not null && ContainerName().IsMatch(container.Name)
        && container.Image is not null && Image().IsMatch(container.Image)
        && Enum.IsDefined(container.Engine)
        && (container.EngineVersion is null || Tag().IsMatch(container.EngineVersion))
        && (container.ComposeProject is null || ComposeProject().IsMatch(container.ComposeProject))
        && container.Port is > 0 and <= 65535;

    /// <summary>A Compose project name as Docker allows it (label <c>com.docker.compose.project</c>).</summary>
    public static bool IsComposeProjectName(string? name) => name is not null && ComposeProject().IsMatch(name);

    private static bool IsValid(DockerComposeProject project) =>
        project.Name is not null && ComposeProject().IsMatch(project.Name)
        && (project.WorkingDir is null || IsWorkingDir(project.WorkingDir))
        && project.RunningContainers >= 0;

    private static bool IsWorkingDir(string value) =>
        value.Length is > 0 and <= MaxWorkingDirLength
        && !value.Any(char.IsControl)
        && (value[0] == '/' || WindowsRoot().IsMatch(value));

    [GeneratedRegex(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ContainerId();

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9_.-]{0,127}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ContainerName();

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._/:@-]{0,254}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Image();

    [GeneratedRegex(@"\A[A-Za-z0-9_][A-Za-z0-9_.-]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Tag();

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9_-]{0,127}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ComposeProject();

    [GeneratedRegex(@"\A[A-Za-z]:\\", RegexOptions.CultureInvariant)]
    private static partial Regex WindowsRoot();
}
