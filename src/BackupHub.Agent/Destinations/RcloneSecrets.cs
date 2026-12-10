using System.Text.Json;
using System.Text.RegularExpressions;
using BackupHub.Contracts.V1;

namespace BackupHub.Agent.Destinations;

/// <summary>
/// The rclone configuration received from the server, validated: only <c>RCLONE_CONFIG_&lt;NAME&gt;_*</c> variables of
/// the remote being used, so the server can never set <c>LD_PRELOAD</c>, <c>PATH</c> or any other variable of the
/// child process (SECURITY.md S1, S5). Never logged.
/// </summary>
public sealed partial class RcloneSecrets
{
    public const int MaxVariables = 16;

    public const int MaxValueLength = 16 * 1024;

    public const int MaxRemoteLength = 4096;

    /// <summary>Values shorter than this are not masked in messages: <c>drive</c> or a scope name are no secret.</summary>
    private const int MinMaskedLength = 8;

    private RcloneSecrets(string remote, IReadOnlyDictionary<string, string> environment, IReadOnlyList<string> maskedValues)
    {
        Remote = remote;
        Environment = environment;
        MaskedValues = maskedValues;
    }

    /// <summary>The remote, <c>name:</c> or <c>name:path</c>.</summary>
    public string Remote { get; }

    public IReadOnlyDictionary<string, string> Environment { get; }

    /// <summary>Every value worth masking, longest first, including the fields of a JSON token.</summary>
    public IReadOnlyList<string> MaskedValues { get; }

    /// <returns>Null when the response does not fit: nothing of it is used.</returns>
    public static RcloneSecrets? TryCreate(GetDestinationSecretsResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        return TryCreate(response.RcloneEnv, response.Remote);
    }

    /// <summary>Same rules for any response carrying rclone variables and the remote they configure.</summary>
    /// <returns>Null when the variables or the remote do not fit: nothing of them is used.</returns>
    public static RcloneSecrets? TryCreate(IReadOnlyDictionary<string, string> rcloneEnvironment, string remote)
    {
        ArgumentNullException.ThrowIfNull(rcloneEnvironment);
        ArgumentNullException.ThrowIfNull(remote);
        var match = RemotePattern().Match(remote);
        if (remote.Length > MaxRemoteLength || !match.Success || remote.Contains('\0', StringComparison.Ordinal)
            || rcloneEnvironment.Count is 0 or > MaxVariables)
        {
            return null;
        }

        var prefix = "RCLONE_CONFIG_" + match.Groups["name"].Value.ToUpperInvariant() + "_";
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        var masked = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, value) in rcloneEnvironment)
        {
            if (!VariablePattern().IsMatch(name) || !name.StartsWith(prefix, StringComparison.Ordinal) || name.Length == prefix.Length
                || value.Length > MaxValueLength || value.Contains('\0', StringComparison.Ordinal))
            {
                return null;
            }

            environment[name] = value;
            AddMasked(masked, value);
        }

        return new RcloneSecrets(remote, environment, [.. masked.OrderByDescending(v => v.Length)]);
    }

    /// <summary>Replaces every secret value found in <paramref name="text"/> by <c>***</c>.</summary>
    public string Mask(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        foreach (var value in MaskedValues)
        {
            text = text.Replace(value, "***", StringComparison.Ordinal);
        }

        return text;
    }

    public override string ToString() => "RcloneSecrets { *** }";

    private static void AddMasked(HashSet<string> masked, string value)
    {
        if (value.Length >= MinMaskedLength)
        {
            masked.Add(value);
        }

        // A token is JSON: rclone may print one of its fields (the access token) rather than the whole value.
        if (!value.StartsWith('{'))
        {
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(value);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.String && property.Value.GetString() is { Length: >= MinMaskedLength } field)
                {
                    masked.Add(field);
                }
            }
        }
        catch (JsonException)
        {
            // Not JSON after all: the whole value is masked already.
        }
    }

    /// <summary>A lower-case remote name, then <c>:</c>, then a path that cannot read as an option.</summary>
    [GeneratedRegex("^(?<name>[a-z][a-z0-9]{0,31}):(?!-)")]
    private static partial Regex RemotePattern();

    [GeneratedRegex("^RCLONE_CONFIG_[A-Z0-9]+_[A-Z0-9_]+$")]
    private static partial Regex VariablePattern();
}
