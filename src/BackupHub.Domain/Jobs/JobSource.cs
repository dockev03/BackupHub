namespace BackupHub.Domain.Jobs;

/// <summary>
/// A source of a job as received: <c>Type</c> says which fields count. Only <c>path</c> exists so far; the database
/// (06a-3) and Compose project (06c) sources add their own fields (PHASE-06).
/// </summary>
public sealed record JobSourceInput(string? Type, string? Path);

/// <summary>What a job backs up: one typed source (DATABASES.md, « Types de source d'un job »).</summary>
public abstract record JobSource
{
    public const string PathType = "path";

    private protected JobSource()
    {
    }

    /// <summary>The name of the type in the API and in the stored JSON.</summary>
    public abstract string Type { get; }

    /// <summary>
    /// The validated source, or null with <paramref name="error"/>. A path must be canonical for the agent's platform
    /// (<see cref="JobSourceRules"/>); whether it is within the agent's roots is checked by the use case.
    /// </summary>
    public static JobSource? TryCreate(JobSourceInput? input, bool windows, out string error)
    {
        if (input is null)
        {
            error = "A source with a type.";
            return null;
        }

        if (!string.Equals(input.Type, PathType, StringComparison.Ordinal))
        {
            error = $"Unknown source type '{input.Type}': {PathType}.";
            return null;
        }

        return JobSourceRules.TryValidateSource(input.Path, windows, out error) ? new PathSource(input.Path!) : null;
    }
}

/// <summary>A file or folder on the agent, canonical and absolute.</summary>
public sealed record PathSource(string Path) : JobSource
{
    public override string Type => PathType;
}
