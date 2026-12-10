namespace BackupHub.Domain.Jobs;

/// <summary>When the agent runs <c>restic prune</c> after <c>forget</c>: it rewrites packs, so it is costly on Google Drive.</summary>
public enum PruneMode
{
    /// <summary>At most once a week per job (default, decision 05a).</summary>
    Weekly,

    /// <summary>After each successful backup that removed snapshots.</summary>
    EachRun,
}

/// <summary>A retention policy as received from the API: absent counts mean 0, an absent mode means weekly.</summary>
/// <param name="PruneMode"><c>weekly</c> or <c>eachRun</c>.</param>
public sealed record RetentionInput(int? KeepLast, int? KeepDaily, int? KeepWeekly, int? KeepMonthly, int? KeepYearly, string? PruneMode);

/// <summary>
/// The snapshots a job keeps (PHASE-05): after a successful backup, the agent runs
/// <c>restic forget --tag bh-job:&lt;jobId&gt; --keep-* ...</c>, then <c>prune</c> per <see cref="Prune"/>. All counts at 0
/// means keep everything: the agent then runs neither.
/// </summary>
public sealed record RetentionPolicy
{
    /// <summary>Far above any sensible policy, well within restic's range.</summary>
    public const int MaxKeep = 10_000;

    public static readonly RetentionPolicy KeepAll = new(0, 0, 0, 0, 0, PruneMode.Weekly);

    private RetentionPolicy(int keepLast, int keepDaily, int keepWeekly, int keepMonthly, int keepYearly, PruneMode prune)
    {
        KeepLast = keepLast;
        KeepDaily = keepDaily;
        KeepWeekly = keepWeekly;
        KeepMonthly = keepMonthly;
        KeepYearly = keepYearly;
        Prune = prune;
    }

    public int KeepLast { get; }

    public int KeepDaily { get; }

    public int KeepWeekly { get; }

    public int KeepMonthly { get; }

    public int KeepYearly { get; }

    public PruneMode Prune { get; }

    /// <summary>No count set: nothing is ever forgotten.</summary>
    public bool KeepsEverything => KeepLast == 0 && KeepDaily == 0 && KeepWeekly == 0 && KeepMonthly == 0 && KeepYearly == 0;

    /// <summary>Rebuilds a policy already validated and stored (no check).</summary>
    public static RetentionPolicy Restore(int keepLast, int keepDaily, int keepWeekly, int keepMonthly, int keepYearly, PruneMode prune) =>
        new(keepLast, keepDaily, keepWeekly, keepMonthly, keepYearly, prune);

    /// <summary>The name of a mode in the API.</summary>
    public static string ModeName(PruneMode mode) => mode == PruneMode.EachRun ? "eachRun" : "weekly";

    /// <param name="policy"><see cref="KeepAll"/> when the input is absent.</param>
    /// <param name="errors">Field (<c>retention.keepLast</c>... <c>retention.pruneMode</c>) to messages, empty when valid.</param>
    public static bool TryCreate(RetentionInput? input, out RetentionPolicy policy, out Dictionary<string, string[]> errors)
    {
        errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        policy = KeepAll;
        if (input is null)
        {
            return true;
        }

        Check(input.KeepLast, "retention.keepLast", errors);
        Check(input.KeepDaily, "retention.keepDaily", errors);
        Check(input.KeepWeekly, "retention.keepWeekly", errors);
        Check(input.KeepMonthly, "retention.keepMonthly", errors);
        Check(input.KeepYearly, "retention.keepYearly", errors);

        PruneMode? mode = input.PruneMode switch
        {
            null or "weekly" => PruneMode.Weekly,
            "eachRun" => PruneMode.EachRun,
            _ => null,
        };
        if (mode is null)
        {
            errors["retention.pruneMode"] = ["Either weekly or eachRun."];
        }

        if (errors.Count > 0)
        {
            return false;
        }

        policy = new RetentionPolicy(
            input.KeepLast ?? 0,
            input.KeepDaily ?? 0,
            input.KeepWeekly ?? 0,
            input.KeepMonthly ?? 0,
            input.KeepYearly ?? 0,
            mode!.Value);
        return true;
    }

    private static void Check(int? value, string field, Dictionary<string, string[]> errors)
    {
        if (value is < 0 or > MaxKeep)
        {
            errors[field] = [$"Between 0 and {MaxKeep}."];
        }
    }
}
