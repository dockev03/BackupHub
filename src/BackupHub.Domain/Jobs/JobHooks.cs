using System.Text.RegularExpressions;

namespace BackupHub.Domain.Jobs;

/// <summary>The hooks of a job as received from the API: names, empty or absent meaning none.</summary>
public sealed record JobHooksInput(string? PreHook, string? PostHook, bool? ContinueOnPreHookFailure);

/// <summary>
/// The hooks a job runs (PHASE-05, "Hooks"): NAMES of hooks declared in the agent's local <c>agent.json</c>, never a
/// command (SECURITY.md S4). Whether the agent declares them is checked by the use case, which knows the agent
/// (<see cref="Undeclared"/>); the agent checks again when it runs them.
/// </summary>
public sealed partial record JobHooks
{
    /// <summary>The agent's own limit on a hook name (<c>AgentOptionsValidator</c>).</summary>
    public const int NameMaxLength = 64;

    public static readonly JobHooks None = new(null, null, false);

    private JobHooks(string? preHook, string? postHook, bool continueOnPreHookFailure)
    {
        PreHook = preHook;
        PostHook = postHook;
        ContinueOnPreHookFailure = continueOnPreHookFailure;
    }

    /// <summary>Run before the backup; null for none.</summary>
    public string? PreHook { get; }

    /// <summary>Run after the run, whatever its end; null for none.</summary>
    public string? PostHook { get; }

    /// <summary>A failed pre-hook only warns and the backup still runs; by default it fails the run.</summary>
    public bool ContinueOnPreHookFailure { get; }

    /// <summary>Rebuilds hooks already validated and stored (no check).</summary>
    public static JobHooks Restore(string? preHook, string? postHook, bool continueOnPreHookFailure) =>
        new(preHook, postHook, continueOnPreHookFailure);

    /// <param name="hooks"><see cref="None"/> when the input is absent.</param>
    /// <param name="errors">Field (<c>hooks.preHook</c>, <c>hooks.postHook</c>) to messages, empty when valid.</param>
    public static bool TryCreate(JobHooksInput? input, out JobHooks hooks, out Dictionary<string, string[]> errors)
    {
        errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        hooks = None;
        if (input is null)
        {
            return true;
        }

        var pre = Normalize(input.PreHook, "hooks.preHook", errors);
        var post = Normalize(input.PostHook, "hooks.postHook", errors);
        if (errors.Count > 0)
        {
            return false;
        }

        hooks = new JobHooks(pre, post, input.ContinueOnPreHookFailure ?? false);
        return true;
    }

    /// <summary>The names of these hooks that are not in <paramref name="available"/> (compared exactly, like the agent).</summary>
    public IReadOnlyList<string> Undeclared(IReadOnlyCollection<string> available)
    {
        ArgumentNullException.ThrowIfNull(available);
        return [.. new[] { PreHook, PostHook }.OfType<string>().Distinct(StringComparer.Ordinal).Where(name => !available.Contains(name, StringComparer.Ordinal))];
    }

    private static string? Normalize(string? name, string field, Dictionary<string, string[]> errors)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        if (!HookName().IsMatch(name))
        {
            errors[field] = [$"A hook name: letters, digits, '.', '_' or '-', {NameMaxLength} characters at most."];
            return null;
        }

        return name;
    }

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex HookName();
}
