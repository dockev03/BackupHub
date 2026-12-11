using BackupHub.Agent.Configuration;
using BackupHub.Agent.Processes;
using Microsoft.Extensions.Options;

namespace BackupHub.Agent.Docker;

/// <summary>A docker command that did not give what the agent needs; the message is fixed and safe to send.</summary>
public sealed class DockerException(string message) : Exception(message);

/// <summary>
/// The <c>docker</c> command line, run without a shell and with an empty environment (SECURITY.md S10): only the fixed
/// commands below exist, and the only arguments taken from elsewhere are container ids checked against
/// <see cref="DockerNames.IsContainerId"/> and a Compose project name checked against
/// <see cref="DockerNames.IsComposeProject"/> (06c). The daemon is the default one of the CLI (local socket or named pipe).
/// </summary>
public sealed class DockerCli(IOptions<AgentOptions> options)
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    /// <summary>For <c>docker stop</c> and <c>docker start</c> of a project's containers (06c).</summary>
    public static readonly TimeSpan DefaultStopStartTimeout = TimeSpan.FromMinutes(2);

    /// <summary>Seconds a container has to stop cleanly before Docker kills it (<c>docker stop -t</c>).</summary>
    public const int StopGraceSeconds = 10;

    /// <summary>Containers given to one <c>docker inspect</c>.</summary>
    public const int InspectBatchSize = 50;

    /// <summary>
    /// What <c>docker inspect</c> prints for each container: one JSON array per line. The environment goes through
    /// <c>split</c>, so only the NAMES of the variables leave the docker process, never their values.
    /// </summary>
    public const string InspectFormat =
        "[{{json .Id}},{{json .Name}},{{json .Config.Image}},"
        + "{{json (index .Config.Labels \"com.docker.compose.project\")}},"
        + "{{json (index .Config.Labels \"com.docker.compose.project.working_dir\")}},"
        + "{{json .Config.ExposedPorts}},"
        + "[{{range $i, $e := .Config.Env}}{{if $i}},{{end}}{{json (index (split $e \"=\") 0)}}{{end}}]]";

    /// <summary>Where the CLI is looked for when <c>docker.path</c> is not set, in this order.</summary>
    public static IReadOnlyList<string> DefaultPaths { get; } = OperatingSystem.IsWindows()
        ? [@"C:\Program Files\Docker\Docker\resources\bin\docker.exe"]
        : OperatingSystem.IsMacOS()
            ? ["/usr/local/bin/docker", "/opt/homebrew/bin/docker", "/Applications/Docker.app/Contents/Resources/bin/docker"]
            : ["/usr/bin/docker", "/usr/local/bin/docker"];

    /// <summary>For each command; shorter in tests.</summary>
    public TimeSpan Timeout { get; init; } = DefaultTimeout;

    /// <summary>For <c>stop</c> and <c>start</c>; shorter in tests.</summary>
    public TimeSpan StopStartTimeout { get; init; } = DefaultStopStartTimeout;

    /// <summary>The configured path, or the first default one that exists; null when there is none.</summary>
    public string? ExecutablePath()
    {
        var configured = options.Value.Docker.Path;
        if (configured is not null)
        {
            return File.Exists(configured) ? configured : null;
        }

        return DefaultPaths.FirstOrDefault(File.Exists);
    }

    /// <summary><c>docker version --format {{.Server.Version}}</c>: fails when the daemon cannot be reached.</summary>
    public async Task<string> ServerVersionAsync(CancellationToken cancellationToken)
    {
        var result = await RunAsync(["version", "--format", "{{.Server.Version}}"], null, cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new DockerException("The Docker daemon could not be reached by the agent.");
        }

        return result.StandardOutput.Trim();
    }

    /// <summary><c>docker ps --quiet --no-trunc</c>: the full ids of the running containers.</summary>
    public async Task<IReadOnlyList<string>> RunningContainerIdsAsync(CancellationToken cancellationToken)
    {
        var lines = new List<string>();
        var result = await RunAsync(["ps", "--quiet", "--no-trunc"], lines, cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new DockerException("The Docker daemon did not list its containers.");
        }

        return lines;
    }

    /// <summary>
    /// <c>docker ps --quiet --no-trunc --filter label=com.docker.compose.project=&lt;project&gt;</c>: the full ids of the
    /// running containers of a checked Compose project, newest first (06c).
    /// </summary>
    public async Task<IReadOnlyList<string>> ProjectContainerIdsAsync(string project, CancellationToken cancellationToken)
    {
        if (!DockerNames.IsComposeProject(project))
        {
            throw new ArgumentException("Only a checked Compose project name is filtered on.", nameof(project));
        }

        var lines = new List<string>();
        var result = await RunAsync(["ps", "--quiet", "--no-trunc", "--filter", $"label=com.docker.compose.project={project}"], lines, cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new DockerException("The Docker daemon did not list the containers of the project.");
        }

        return [.. lines.Select(l => l.Trim()).Where(DockerNames.IsContainerId).Distinct(StringComparer.Ordinal)];
    }

    /// <summary><c>docker stop -t 10 &lt;id&gt;...</c> of checked ids (06c).</summary>
    public async Task StopAsync(IReadOnlyList<string> containerIds, CancellationToken cancellationToken)
    {
        var result = await RunAsync(["stop", "-t", StopGraceSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture), .. Checked(containerIds)], null, cancellationToken, StopStartTimeout);
        if (result.ExitCode != 0)
        {
            throw new DockerException("The Docker daemon did not stop every container of the project.");
        }
    }

    /// <summary>
    /// <c>docker start &lt;id&gt;...</c> of checked ids, in the order given (06c). A container already running is left
    /// as it is.
    /// </summary>
    public async Task StartAsync(IReadOnlyList<string> containerIds, CancellationToken cancellationToken)
    {
        var result = await RunAsync(["start", .. Checked(containerIds)], null, cancellationToken, StopStartTimeout);
        if (result.ExitCode != 0)
        {
            throw new DockerException(result.StandardError.Contains("No such container", StringComparison.Ordinal)
                ? "A container of the project no longer exists."
                : "The Docker daemon did not start every container of the project again.");
        }
    }

    private static IReadOnlyList<string> Checked(IReadOnlyList<string> containerIds)
    {
        ArgumentNullException.ThrowIfNull(containerIds);
        if (containerIds.Count == 0 || containerIds.Any(id => !DockerNames.IsContainerId(id)))
        {
            throw new ArgumentException("Only full container ids are stopped or started.", nameof(containerIds));
        }

        return containerIds;
    }

    /// <summary>
    /// <c>docker inspect --type container --format <see cref="InspectFormat"/></c> of checked ids: one line per
    /// container. A container gone meanwhile is only missing from the lines.
    /// </summary>
    public async Task<IReadOnlyList<string>> InspectAsync(IReadOnlyList<string> containerIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(containerIds);
        if (containerIds.Any(id => !DockerNames.IsContainerId(id)))
        {
            throw new ArgumentException("Only full container ids are inspected.", nameof(containerIds));
        }

        var lines = new List<string>();
        foreach (var batch in containerIds.Chunk(InspectBatchSize))
        {
            var before = lines.Count;
            var result = await RunAsync(["inspect", "--type", "container", "--format", InspectFormat, .. batch], lines, cancellationToken);
            if (result.ExitCode != 0 && lines.Count == before)
            {
                // Every container of the batch stopped since ps, or the daemon refused: nothing to read.
                if (!result.StandardError.Contains("No such container", StringComparison.Ordinal))
                {
                    throw new DockerException("The Docker daemon did not describe its containers.");
                }
            }
        }

        return lines;
    }

    /// <summary>
    /// <c>docker inspect --type container --format &lt;template&gt; &lt;id&gt;</c> with a template built by the agent from a
    /// closed list of variable names (<see cref="Databases.ContainerCredentials.InspectFormat"/>), at the time of a dump
    /// only. The lines hold values: they are never logged and never leave the agent (SECURITY.md S9).
    /// </summary>
    public async Task<IReadOnlyList<string>> InspectVariablesAsync(string containerId, string format, CancellationToken cancellationToken)
    {
        if (!DockerNames.IsContainerId(containerId))
        {
            throw new ArgumentException("Only a full container id is inspected.", nameof(containerId));
        }

        var lines = new List<string>();
        var result = await RunAsync(["inspect", "--type", "container", "--format", format, containerId], lines, cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new DockerException(result.StandardError.Contains("No such container", StringComparison.Ordinal)
                ? "The container is not running any more: run a discovery."
                : "The Docker daemon did not describe the container.");
        }

        return lines;
    }

    private async Task<ChildProcessResult> RunAsync(IReadOnlyList<string> arguments, List<string>? lines, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        var path = ExecutablePath() ?? throw new DockerException("The docker command line was not found: set docker.path in agent.json.");
        Action<string>? onLine = lines is null ? null : line =>
        {
            if (line.Length > 0)
            {
                lines.Add(line);
            }
        };
        ChildProcessResult result;
        try
        {
            result = await ChildProcessRunner.RunAsync(
                new ChildProcessStart(path, arguments, new Dictionary<string, string>(), timeout ?? Timeout, onLine), cancellationToken);
        }
        catch (ChildProcessStartException)
        {
            throw new DockerException("The docker command line could not be started.");
        }

        if (result.TimedOut)
        {
            throw new DockerException("The Docker daemon did not answer in time.");
        }

        return result;
    }
}
