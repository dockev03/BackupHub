namespace BackupHub.Domain.Agents;

/// <summary>
/// A group or a tag an administrator puts on agents (F44). Both share the same shape (name, colour, many-to-many with
/// agents) and differ by <see cref="Kind"/>, which the UI uses to filter and to label them.
/// </summary>
public sealed class AgentLabel
{
    public const int NameMaxLength = 64;

    /// <summary>At most this many groups, and this many tags, per tenant.</summary>
    public const int MaxPerKind = 100;

    /// <summary>
    /// The closed palette: keys that the front maps to design tokens, never a free colour (DESIGN-SYSTEM.md). Stored
    /// as the key.
    /// </summary>
    public static readonly IReadOnlyList<string> Colors = ["gray", "orange", "red", "green", "teal", "blue", "violet", "pink"];

    public const string DefaultColor = "gray";

    private AgentLabel()
    {
    }

    public Guid Id { get; private init; }

    public Guid TenantId { get; private init; }

    public AgentLabelKind Kind { get; private init; }

    public string Name { get; private set; } = string.Empty;

    public string Color { get; private set; } = DefaultColor;

    public DateTimeOffset CreatedAt { get; private init; }

    /// <summary>A name is trimmed, from 1 to <see cref="NameMaxLength"/> characters, without control characters.</summary>
    public static bool TryNormalizeName(string? name, out string normalized, out string error)
    {
        normalized = name?.Trim() ?? string.Empty;
        if (normalized.Length is 0 or > NameMaxLength)
        {
            error = $"Between 1 and {NameMaxLength} characters.";
            return false;
        }

        if (normalized.Any(char.IsControl))
        {
            error = "No control characters.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    /// <summary>Null or empty gives <see cref="DefaultColor"/>; anything outside <see cref="Colors"/> is refused.</summary>
    public static bool TryNormalizeColor(string? color, out string normalized, out string error)
    {
        normalized = string.IsNullOrWhiteSpace(color) ? DefaultColor : color.Trim().ToLowerInvariant();
        if (!Colors.Contains(normalized, StringComparer.Ordinal))
        {
            error = $"One of: {string.Join(", ", Colors)}.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    /// <exception cref="ArgumentException">The name or the colour is not valid: validate with the <c>TryNormalize</c> methods first.</exception>
    public static AgentLabel Create(Guid id, AgentLabelKind kind, string name, string? color, DateTimeOffset now)
    {
        if (!Enum.IsDefined(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind));
        }

        var label = new AgentLabel { Id = id, Kind = kind, CreatedAt = now.ToUniversalTime() };
        label.Update(name, color);
        return label;
    }

    /// <exception cref="ArgumentException">The name or the colour is not valid.</exception>
    public void Update(string name, string? color)
    {
        if (!TryNormalizeName(name, out var normalizedName, out var nameError))
        {
            throw new ArgumentException(nameError, nameof(name));
        }

        if (!TryNormalizeColor(color, out var normalizedColor, out var colorError))
        {
            throw new ArgumentException(colorError, nameof(color));
        }

        Name = normalizedName;
        Color = normalizedColor;
    }
}

public enum AgentLabelKind
{
    Group,
    Tag,
}

/// <summary>An agent carries a group or a tag. The tenant is that of the agent and the label (S19).</summary>
public sealed class AgentLabelAssignment
{
    private AgentLabelAssignment()
    {
    }

    public Guid TenantId { get; private init; }

    public Guid AgentId { get; private init; }

    public Guid LabelId { get; private init; }

    public static AgentLabelAssignment Create(Guid agentId, Guid labelId) => new() { AgentId = agentId, LabelId = labelId };
}
