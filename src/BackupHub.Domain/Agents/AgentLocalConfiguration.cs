namespace BackupHub.Domain.Agents;

/// <summary>
/// The roots and hook names an agent declares in its local configuration (<c>Hello</c>). Read-only for the server
/// (SECURITY.md S2): stored for display and for checking jobs, never sent back to widen anything. Validated here: the
/// values come from the network and end up in the UI.
/// </summary>
public sealed record AgentLocalConfiguration
{
    public const int MaxRoots = 64;
    public const int RootMaxLength = 4096;
    public const int MaxHooks = 64;
    public const int HookNameMaxLength = 64;

    private AgentLocalConfiguration(IReadOnlyList<string> allowedRoots, IReadOnlyList<string> availableHooks)
    {
        AllowedRoots = allowedRoots;
        AvailableHooks = availableHooks;
    }

    public IReadOnlyList<string> AllowedRoots { get; }

    public IReadOnlyList<string> AvailableHooks { get; }

    /// <summary>Validates the declared values; returns null with the reason when one is not acceptable.</summary>
    public static AgentLocalConfiguration? TryCreate(IEnumerable<string>? allowedRoots, IEnumerable<string>? availableHooks, out string? error)
    {
        error = null;
        var roots = (allowedRoots ?? []).ToList();
        if (roots.Count > MaxRoots || roots.Any(r => !IsAcceptable(r, RootMaxLength)))
        {
            error = "allowedRoots";
            return null;
        }

        var hooks = (availableHooks ?? []).ToList();
        if (hooks.Count > MaxHooks || hooks.Any(h => !IsAcceptable(h, HookNameMaxLength)))
        {
            error = "availableHooks";
            return null;
        }

        return new AgentLocalConfiguration(
            [.. roots.Distinct(StringComparer.Ordinal)],
            [.. hooks.Distinct(StringComparer.Ordinal)]);
    }

    private static bool IsAcceptable(string? value, int maxLength) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maxLength && !value.Any(char.IsControl);
}
