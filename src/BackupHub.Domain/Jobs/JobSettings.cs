using BackupHub.Domain.Alerts;

namespace BackupHub.Domain.Jobs;

/// <summary>
/// The editable part of a job, validated: a trimmed name, 1 to <see cref="MaxSources"/> typed sources (paths canonical)
/// and up to <see cref="MaxExcludes"/> exclusions, duplicates removed in order. Whether the paths are within the agent's
/// roots is checked by the use case, which knows the agent.
/// </summary>
public sealed record JobSettings
{
    public const int NameMaxLength = 64;
    public const int MaxSources = 64;
    public const int MaxExcludes = 128;

    private JobSettings(string name, bool enabled, IReadOnlyList<JobSource> sources, IReadOnlyList<string> excludes)
    {
        Name = name;
        Enabled = enabled;
        Sources = sources;
        Excludes = excludes;
    }

    public string Name { get; }

    public bool Enabled { get; }

    public IReadOnlyList<JobSource> Sources { get; }

    /// <summary>The paths of the <see cref="PathSource"/> sources, in order.</summary>
    public IEnumerable<string> Paths => Sources.OfType<PathSource>().Select(s => s.Path);

    /// <summary>The instances of the <see cref="DatabaseSource"/> sources, in order.</summary>
    public IEnumerable<Guid> DatabaseInstanceIds => Sources.OfType<DatabaseSource>().Select(s => s.InstanceId);

    /// <summary>The projects of the <see cref="ComposeProjectSource"/> sources, in order.</summary>
    public IEnumerable<string> ComposeProjects => Sources.OfType<ComposeProjectSource>().Select(s => s.Project);

    public IReadOnlyList<string> Excludes { get; }

    /// <summary>The Compose project stopped during the backup (F04); null: none. Validated apart by <see cref="DockerConsistency.TryCreate"/>.</summary>
    public DockerConsistency? DockerConsistency { get; init; }

    /// <summary>The upload limit (F12); null means unlimited. Validated apart by <see cref="BandwidthLimit.TryCreate"/>.</summary>
    public BandwidthLimit? Bandwidth { get; init; }

    /// <summary>When the job runs on its own; null means only on demand. Validated apart by <see cref="JobSchedule.TryCreate"/>.</summary>
    public JobSchedule? Schedule { get; init; }

    /// <summary>The snapshots kept. Validated apart by <see cref="RetentionPolicy.TryCreate"/>.</summary>
    public RetentionPolicy Retention { get; init; } = RetentionPolicy.KeepAll;

    /// <summary>The local hooks run around the backup. Validated apart by <see cref="JobHooks.TryCreate"/>.</summary>
    public JobHooks Hooks { get; init; } = JobHooks.None;

    /// <summary>The e-mail alerts (F36). Validated apart by <see cref="JobAlerts.TryCreate"/>.</summary>
    public JobAlerts Alerts { get; init; } = JobAlerts.Default;

    /// <param name="windows">The agent runs Windows: its paths follow the Windows rules (<see cref="JobSourceRules"/>).</param>
    /// <param name="errors">Field name (<c>name</c>, <c>sources</c>, <c>excludes</c>) to messages, empty when valid.</param>
    public static bool TryCreate(
        string? name,
        bool enabled,
        IReadOnlyList<JobSourceInput?>? sources,
        IReadOnlyList<string?>? excludes,
        bool windows,
        out JobSettings? settings,
        out Dictionary<string, string[]> errors)
    {
        errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        settings = null;

        var trimmed = name?.Trim() ?? string.Empty;
        if (trimmed.Length is 0 or > NameMaxLength || trimmed.Any(char.IsControl))
        {
            errors["name"] = [$"Between 1 and {NameMaxLength} characters, without control characters."];
        }

        sources ??= [];
        var valid = new List<JobSource>(sources.Count);
        if (sources.Count is 0 or > MaxSources)
        {
            errors["sources"] = [$"Between 1 and {MaxSources} sources."];
        }
        else
        {
            var invalid = new List<string>();
            foreach (var input in sources)
            {
                if (JobSource.TryCreate(input, windows, out var error) is { } source)
                {
                    valid.Add(source);
                }
                else
                {
                    invalid.Add(input?.Path is { } path ? $"{path}: {error}" : error);
                }
            }

            // One source per instance: its databases are listed once (or all of them).
            if (valid.OfType<DatabaseSource>().GroupBy(s => s.InstanceId).Any(g => g.Count() > 1))
            {
                invalid.Add("A database instance appears in two sources: list its databases in one.");
            }

            if (valid.OfType<ComposeProjectSource>().GroupBy(s => s.Project, StringComparer.Ordinal).Any(g => g.Count() > 1))
            {
                invalid.Add("A Compose project appears in two sources.");
            }

            if (invalid.Count > 0)
            {
                errors["sources"] = [.. invalid];
            }
        }

        excludes ??= [];
        if (excludes.Count > MaxExcludes)
        {
            errors["excludes"] = [$"At most {MaxExcludes} exclusions."];
        }
        else if (excludes.Any(e => !JobSourceRules.TryValidateExclude(e, out _)))
        {
            JobSourceRules.TryValidateExclude(null, out var error);
            errors["excludes"] = [error];
        }

        if (errors.Count > 0)
        {
            return false;
        }

        settings = new JobSettings(
            trimmed,
            enabled,
            [.. valid.Distinct()],
            [.. excludes.OfType<string>().Distinct(StringComparer.Ordinal)]);
        return true;
    }
}
