using System.Text.RegularExpressions;
using BackupHub.Domain.Alerts;

namespace BackupHub.Domain.Jobs;

/// <summary>A parameter of a template: <c>{Name}</c> in a source path, a Compose project or an exclusion is replaced when the template is applied.</summary>
/// <param name="DefaultValue">Used when no value is given; null makes the value required.</param>
public sealed record TemplateParameter(string Name, string? DefaultValue);

/// <summary>
/// What a template carries of a job (F40): the same fields as the creation of a job, with <c>{parameters}</c> allowed in
/// the paths and projects of the sources and in the exclusions. Neither the agent nor the destination: they are chosen
/// when the template is applied. Stored as it is received, validated again for each agent when applied.
/// </summary>
public sealed record JobTemplateDefinition(
    IReadOnlyList<JobSourceInput?>? Sources,
    IReadOnlyList<string?>? Excludes = null,
    BandwidthLimitInput? Bandwidth = null,
    JobScheduleInput? Schedule = null,
    RetentionInput? Retention = null,
    JobHooksInput? Hooks = null,
    JobAlertsInput? Alerts = null,
    DockerConsistencyInput? DockerConsistency = null);

/// <summary>A template as received from the API.</summary>
public sealed record JobTemplateInput(
    string? Name,
    string? Description,
    IReadOnlyList<TemplateParameter?>? Parameters,
    JobTemplateDefinition? Definition);

/// <summary>A template that passed <see cref="JobTemplate.TryValidate"/>.</summary>
public sealed record ValidJobTemplate(
    string Name,
    string? Description,
    IReadOnlyList<TemplateParameter> Parameters,
    JobTemplateDefinition Definition);

/// <summary>
/// A reusable job definition of the tenant (F40). Applying it to agents creates one ordinary job per agent: no link is
/// kept, so changing the template later changes none of them (decision 10a-1). The built-in templates are not stored
/// (<see cref="BuiltInJobTemplates"/>).
/// </summary>
public sealed partial class JobTemplate
{
    public const int NameMaxLength = 64;
    public const int DescriptionMaxLength = 500;
    public const int MaxParameters = 10;
    public const int ParameterNameMaxLength = 32;
    public const int ValueMaxLength = 512;
    public const int MaxPerTenant = 100;

    private JobTemplate()
    {
    }

    public Guid Id { get; private init; }

    public Guid TenantId { get; private init; }

    public string Name { get; private set; } = string.Empty;

    public string? Description { get; private set; }

    public IReadOnlyList<TemplateParameter> Parameters { get; private set; } = [];

    public JobTemplateDefinition Definition { get; private set; } = new([]);

    public DateTimeOffset CreatedAt { get; private init; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public static JobTemplate Create(Guid id, ValidJobTemplate template, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(template);
        var created = new JobTemplate { Id = id, CreatedAt = now.ToUniversalTime() };
        created.Apply(template, now);
        return created;
    }

    public void Apply(ValidJobTemplate template, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(template);
        Name = template.Name;
        Description = template.Description;
        Parameters = template.Parameters;
        Definition = template.Definition;
        UpdatedAt = now.ToUniversalTime();
    }

    /// <summary>
    /// A trimmed name (1 to 64), a description (500 at most), up to 10 distinct parameters named like
    /// <c>dockerVolumesRoot</c>, and a definition whose <c>{placeholders}</c> are all declared. The sources and the other
    /// fields are validated when the template is applied, because they depend on the agent.
    /// </summary>
    public static bool TryValidate(JobTemplateInput? input, out ValidJobTemplate? template, out Dictionary<string, string[]> errors)
    {
        errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        template = null;
        var name = input?.Name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > NameMaxLength || name.Any(char.IsControl))
        {
            errors["name"] = [$"The name is required, {NameMaxLength} characters at most, without control characters."];
        }

        var description = input?.Description?.Trim();
        if (description is { Length: > DescriptionMaxLength })
        {
            errors["description"] = [$"The description is {DescriptionMaxLength} characters at most."];
        }

        var parameters = ValidateParameters(input?.Parameters, errors);
        var definition = input?.Definition;
        if (definition?.Sources is not { Count: > 0 })
        {
            errors["definition.sources"] = ["A template needs at least one source."];
        }
        else if (parameters is not null)
        {
            var unknown = Placeholders(definition).Where(p => !parameters.Any(x => string.Equals(x.Name, p, StringComparison.Ordinal))).Distinct(StringComparer.Ordinal).ToArray();
            if (unknown.Length > 0)
            {
                errors["definition"] = [$"Undeclared parameters: {string.Join(", ", unknown)}."];
            }
        }

        if (errors.Count > 0)
        {
            return false;
        }

        template = new ValidJobTemplate(name!, string.IsNullOrEmpty(description) ? null : description, parameters!, definition!);
        return true;
    }

    /// <summary>The names of the <c>{placeholders}</c> in the sources and exclusions of the definition.</summary>
    public static IEnumerable<string> Placeholders(JobTemplateDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return TextFields(definition).SelectMany(text => PlaceholderPattern().Matches(text).Select(m => m.Groups[1].Value));
    }

    /// <summary>
    /// The definition with every <c>{parameter}</c> replaced by its value (or default). Values are checked here
    /// (size, no control character, every parameter known and given); the resulting sources are validated like any other
    /// source, against the agent's platform and roots, so a value cannot widen what the agent allows (S2).
    /// </summary>
    public static bool TryExpand(
        IReadOnlyList<TemplateParameter> parameters,
        JobTemplateDefinition definition,
        IReadOnlyDictionary<string, string>? values,
        out JobTemplateDefinition? expanded,
        out Dictionary<string, string[]> errors)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(definition);
        errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        expanded = null;
        var given = values ?? new Dictionary<string, string>();
        var final = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in given.Keys.Where(k => !parameters.Any(p => string.Equals(p.Name, k, StringComparison.Ordinal))))
        {
            errors[$"values.{key}"] = ["Unknown parameter."];
        }

        foreach (var parameter in parameters)
        {
            var value = given.TryGetValue(parameter.Name, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : parameter.DefaultValue;
            if (string.IsNullOrEmpty(value))
            {
                errors[$"values.{parameter.Name}"] = ["A value is required."];
            }
            else if (value.Length > ValueMaxLength || value.Any(char.IsControl))
            {
                errors[$"values.{parameter.Name}"] = [$"{ValueMaxLength} characters at most, without control characters."];
            }
            else
            {
                final[parameter.Name] = value;
            }
        }

        if (errors.Count > 0)
        {
            return false;
        }

        string? Replace(string? text) => text is null ? null : PlaceholderPattern().Replace(text, m => final.TryGetValue(m.Groups[1].Value, out var r) ? r : m.Value);
        expanded = definition with
        {
            Sources = definition.Sources?.Select(s => s is null ? null : s with { Path = Replace(s.Path), Project = Replace(s.Project) }).ToArray(),
            Excludes = definition.Excludes?.Select(Replace).ToArray(),
        };
        return true;
    }

    private static IEnumerable<string> TextFields(JobTemplateDefinition definition)
    {
        foreach (var source in definition.Sources ?? [])
        {
            if (source?.Path is { } path)
            {
                yield return path;
            }

            if (source?.Project is { } project)
            {
                yield return project;
            }
        }

        foreach (var exclude in definition.Excludes ?? [])
        {
            if (exclude is not null)
            {
                yield return exclude;
            }
        }
    }

    private static List<TemplateParameter>? ValidateParameters(IReadOnlyList<TemplateParameter?>? input, Dictionary<string, string[]> errors)
    {
        var parameters = new List<TemplateParameter>();
        foreach (var parameter in input ?? [])
        {
            if (parameter is null || !ParameterNamePattern().IsMatch(parameter.Name ?? string.Empty))
            {
                errors["parameters"] = [$"A parameter name is a letter followed by letters and digits ({ParameterNameMaxLength} at most)."];
                return null;
            }

            if (parameter.DefaultValue is { } d && (d.Length > ValueMaxLength || d.Any(char.IsControl)))
            {
                errors["parameters"] = [$"A default value is {ValueMaxLength} characters at most, without control characters."];
                return null;
            }

            parameters.Add(parameter with { DefaultValue = string.IsNullOrWhiteSpace(parameter.DefaultValue) ? null : parameter.DefaultValue.Trim() });
        }

        if (parameters.Count > MaxParameters)
        {
            errors["parameters"] = [$"{MaxParameters} parameters at most."];
            return null;
        }

        if (parameters.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != parameters.Count)
        {
            errors["parameters"] = ["Parameter names must be distinct."];
            return null;
        }

        return parameters;
    }

    [GeneratedRegex(@"\{([A-Za-z][A-Za-z0-9]{0,31})\}", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex PlaceholderPattern();

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9]{0,31}$", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ParameterNamePattern();
}
