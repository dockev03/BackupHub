using BackupHub.Domain.Databases;

namespace BackupHub.Domain.Jobs;

/// <summary>The Docker consistency mode of a job as received from the API: absent (null) means off.</summary>
public sealed record DockerConsistencyInput(string? Project, int? MaxStopSeconds);

/// <summary>
/// Stop a discovered Compose project while the job backs up its files (F04, DATABASES.md « Mode cohérence Docker »):
/// the agent stops the project's running containers after the database dumps, backs up the paths and Compose sources,
/// then starts them again whatever happens. Beyond <see cref="MaxStopSeconds"/> it starts them again and fails the run.
/// The agent does it only when <c>docker.allowStopContainers</c> is set in its own <c>agent.json</c> (SECURITY.md S10).
/// </summary>
public sealed record DockerConsistency
{
    public const int DefaultMaxStopSeconds = 1800;
    public const int MinMaxStopSeconds = 60;
    public const int MaxMaxStopSeconds = 21600;

    private DockerConsistency(string project, int maxStopSeconds)
    {
        Project = project;
        MaxStopSeconds = maxStopSeconds;
    }

    /// <summary>A project of the agent's last discovery (checked by the use case).</summary>
    public string Project { get; }

    /// <summary>The longest stop: <see cref="MinMaxStopSeconds"/> to <see cref="MaxMaxStopSeconds"/>.</summary>
    public int MaxStopSeconds { get; }

    /// <summary>Rebuilds a mode already validated and stored (no check); null when the job has none.</summary>
    public static DockerConsistency? Restore(string? project, int maxStopSeconds) =>
        project is null ? null : new DockerConsistency(project, maxStopSeconds);

    /// <param name="consistency">Null when the input is absent: the job stops nothing.</param>
    /// <param name="errors">Field (<c>dockerConsistency.project</c>, <c>dockerConsistency.maxStopSeconds</c>) to messages.</param>
    public static bool TryCreate(DockerConsistencyInput? input, out DockerConsistency? consistency, out Dictionary<string, string[]> errors)
    {
        errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        consistency = null;
        if (input is null)
        {
            return true;
        }

        if (!DockerDiscovery.IsComposeProjectName(input.Project))
        {
            errors["dockerConsistency.project"] = ["A discovered Compose project: lowercase letters, digits, '_' or '-'."];
        }

        var seconds = input.MaxStopSeconds ?? DefaultMaxStopSeconds;
        if (seconds is < MinMaxStopSeconds or > MaxMaxStopSeconds)
        {
            errors["dockerConsistency.maxStopSeconds"] = [$"Between {MinMaxStopSeconds} and {MaxMaxStopSeconds} seconds."];
        }

        if (errors.Count > 0)
        {
            return false;
        }

        consistency = new DockerConsistency(input.Project!, seconds);
        return true;
    }
}
