using System.Text.RegularExpressions;

namespace BackupHub.Agent.Docker;

/// <summary>
/// What the agent accepts from the daemon before keeping or reporting it. A container with anything else (a name with
/// a quote, a semicolon, a <c>$(...)</c>...) is left out of the discovery: it can never become an argument later.
/// </summary>
public static partial class DockerNames
{
    public const int MaxWorkingDirLength = 4096;

    /// <summary>A full container id: 64 lowercase hexadecimal digits.</summary>
    public static bool IsContainerId(string? value) => value is not null && ContainerId().IsMatch(value);

    /// <summary>Docker's own rule for a container name, bounded to 128 characters.</summary>
    public static bool IsContainerName(string? value) => value is not null && ContainerName().IsMatch(value);

    /// <summary>An image reference: registry, path, tag or digest, 255 characters at most.</summary>
    public static bool IsImage(string? value) => value is not null && Image().IsMatch(value);

    /// <summary>Compose's rule for a project name, bounded to 128 characters.</summary>
    public static bool IsComposeProject(string? value) => value is not null && ComposeProject().IsMatch(value);

    /// <summary>An absolute path of the Docker host (Unix or Windows), without control character.</summary>
    public static bool IsWorkingDir(string? value) =>
        value is { Length: > 0 and <= MaxWorkingDirLength }
        && !value.Any(char.IsControl)
        && (value[0] == '/' || WindowsRoot().IsMatch(value));

    [GeneratedRegex(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ContainerId();

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9_.-]{0,127}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ContainerName();

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._/:@-]{0,254}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Image();

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9_-]{0,127}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ComposeProject();

    [GeneratedRegex(@"\A[A-Za-z]:\\", RegexOptions.CultureInvariant)]
    private static partial Regex WindowsRoot();
}
