using System.Text.RegularExpressions;

namespace BackupHub.Domain.Maintenance;

/// <summary>
/// An integrity check of a repository (07b, F20, DATA-MODEL.md): <c>restic check</c>, reading
/// <see cref="ReadDataPercent"/> % of the data, run by the repository's agent with the secrets of one of its jobs. A
/// check that ran ends <see cref="OperationStatus.Succeeded"/>, <see cref="Damaged"/> or not; a failed one could not
/// run and says nothing of the repository.
/// </summary>
public sealed partial class IntegrityCheck : MaintenanceOperation
{
    public const int MaxBrokenPacks = 20;

    public const int MaxErrors = 20;

    public const int ErrorMaxLength = 1024;

    private IntegrityCheck()
    {
    }

    public Guid RepositoryId { get; private init; }

    /// <summary>0: the structure only; 1 to 100: the share of the data read (<c>--read-data-subset</c>).</summary>
    public int ReadDataPercent { get; private init; }

    /// <summary>Set on success: restic found errors.</summary>
    public bool? Damaged { get; private set; }

    public int? ErrorCount { get; private set; }

    /// <summary>Ids of the damaged pack files (64 hexadecimal digits), at most <see cref="MaxBrokenPacks"/>.</summary>
    public List<string> BrokenPacks { get; private set; } = [];

    /// <summary>restic's error messages (masked by the agent), at most <see cref="MaxErrors"/>.</summary>
    public List<string> Errors { get; private set; } = [];

    public static bool IsValidPercent(int percent) => percent is >= 0 and <= 100;

    public static IntegrityCheck Request(
        Guid id,
        Guid repositoryId,
        Guid jobId,
        Guid agentId,
        int readDataPercent,
        OperationTrigger trigger,
        Guid? requestedBy,
        DateTimeOffset now)
    {
        if (!IsValidPercent(readDataPercent))
        {
            throw new ArgumentOutOfRangeException(nameof(readDataPercent), readDataPercent, "Between 0 and 100.");
        }

        var at = now.ToUniversalTime();
        return new IntegrityCheck
        {
            Id = id,
            RepositoryId = repositoryId,
            JobId = jobId,
            AgentId = agentId,
            ReadDataPercent = readDataPercent,
            Trigger = trigger,
            RequestedBy = requestedBy,
            Status = OperationStatus.Pending,
            RequestedAt = at,
            LastSeenAt = at,
        };
    }

    /// <summary>The end of the check, once. A success carries what restic found, bounded and cleaned (a faulty agent is not trusted).</summary>
    public bool Finish(
        OperationStatus status,
        DateTimeOffset finishedAt,
        long? durationMs,
        string? message,
        IntegrityFindings? findings,
        DateTimeOffset now)
    {
        if (!End(status, finishedAt, durationMs, message, now))
        {
            return false;
        }

        if (status == OperationStatus.Succeeded)
        {
            var packs = (findings?.BrokenPacks ?? []).Where(p => p is not null && PackIdPattern().IsMatch(p)).Distinct(StringComparer.Ordinal).Take(MaxBrokenPacks).ToList();
            var errors = (findings?.Errors ?? []).Select(e => Bounded(e, ErrorMaxLength)).OfType<string>().Take(MaxErrors).ToList();
            var count = (int)Math.Min(int.MaxValue, Math.Max(findings?.ErrorCount ?? 0, 0));
            Damaged = (findings?.Damaged ?? false) || count > 0 || packs.Count > 0;
            ErrorCount = count;
            BrokenPacks = packs;
            Errors = errors;
        }

        return true;
    }

    [GeneratedRegex(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex PackIdPattern();
}

/// <summary>What an agent reported of a check that ran (protocol <c>IntegrityResult</c>).</summary>
public sealed record IntegrityFindings(bool Damaged, long ErrorCount, IReadOnlyList<string> BrokenPacks, IReadOnlyList<string> Errors);
