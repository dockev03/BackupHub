using BackupHub.Domain.Databases;

namespace BackupHub.Domain.Jobs;

/// <summary>
/// A source of a job as received: <c>Type</c> says which fields count. <c>path</c> uses <c>Path</c>; <c>database</c>
/// uses <c>InstanceId</c> and <c>Databases</c> (empty or absent: every database of the instance). The Compose project
/// source (06c) adds its own fields (PHASE-06).
/// </summary>
public sealed record JobSourceInput(string? Type, string? Path, Guid? InstanceId = null, IReadOnlyList<string?>? Databases = null);

/// <summary>What a job backs up: one typed source (DATABASES.md, « Types de source d'un job »).</summary>
public abstract record JobSource
{
    public const string PathType = "path";

    public const string DatabaseType = "database";

    private protected JobSource()
    {
    }

    /// <summary>The name of the type in the API and in the stored JSON.</summary>
    public abstract string Type { get; }

    /// <summary>
    /// The validated source, or null with <paramref name="error"/>. A path must be canonical for the agent's platform
    /// (<see cref="JobSourceRules"/>); whether it is within the agent's roots, or whether a database instance is the
    /// agent's, is checked by the use case.
    /// </summary>
    public static JobSource? TryCreate(JobSourceInput? input, bool windows, out string error)
    {
        if (input is null)
        {
            error = "A source with a type.";
            return null;
        }

        if (string.Equals(input.Type, PathType, StringComparison.Ordinal))
        {
            return JobSourceRules.TryValidateSource(input.Path, windows, out error) ? new PathSource(input.Path!) : null;
        }

        if (string.Equals(input.Type, DatabaseType, StringComparison.Ordinal))
        {
            return DatabaseSource.TryCreate(input, out error);
        }

        error = $"Unknown source type '{input.Type}': {PathType} or {DatabaseType}.";
        return null;
    }
}

/// <summary>A file or folder on the agent, canonical and absolute.</summary>
public sealed record PathSource(string Path) : JobSource
{
    public override string Type => PathType;
}

/// <summary>
/// Databases of an instance of the job's agent (F01): each one becomes its own snapshot, tagged
/// <c>bh-db:&lt;instance&gt;/&lt;base&gt;</c>. An empty list means every database the agent finds, system ones excepted.
/// </summary>
public sealed record DatabaseSource : JobSource
{
    public const int MaxDatabases = 64;

    public DatabaseSource(Guid instanceId, IReadOnlyList<string> databases)
    {
        ArgumentNullException.ThrowIfNull(databases);
        InstanceId = instanceId;
        Databases = databases;
    }

    public override string Type => DatabaseType;

    public Guid InstanceId { get; }

    /// <summary>Names checked by <see cref="DatabaseNames.IsDatabaseName"/>, without duplicates; empty for all.</summary>
    public IReadOnlyList<string> Databases { get; }

    public bool Equals(DatabaseSource? other) =>
        other is not null && InstanceId == other.InstanceId && Databases.SequenceEqual(other.Databases, StringComparer.Ordinal);

    public override int GetHashCode() => Databases.Aggregate(InstanceId.GetHashCode(), (hash, name) => HashCode.Combine(hash, name));

    internal static DatabaseSource? TryCreate(JobSourceInput input, out string error)
    {
        if (input.InstanceId is not { } instanceId || instanceId == Guid.Empty)
        {
            error = "A database source names its instance (instanceId).";
            return null;
        }

        var databases = input.Databases ?? [];
        if (databases.Count > MaxDatabases)
        {
            error = $"At most {MaxDatabases} databases per source (none: all of them).";
            return null;
        }

        if (databases.Any(d => !DatabaseNames.IsDatabaseName(d)))
        {
            // The name itself is not repeated: it may hold anything, control characters included.
            error = $"A database name is invalid: letters, digits, '_', '$' or '-' ({DatabaseNames.MaxDatabaseNameLength} characters at most), not starting with '-' or '_'.";
            return null;
        }

        error = string.Empty;
        return new DatabaseSource(instanceId, [.. databases.OfType<string>().Distinct(StringComparer.Ordinal)]);
    }
}
