using System.Globalization;
using System.Text.RegularExpressions;

namespace BackupHub.Agent.Updates;

/// <summary>
/// The trusted comment of an update signature (F41): <c>product=&lt;service name&gt; version=X.Y.Z rid=&lt;runtime id&gt;</c>,
/// three keys in any order, separated by one space, nothing else. Signed with the package, it binds the package to a
/// brand, a platform and a version: a compromised server can neither replay an older signed package nor send the
/// package of another platform.
/// </summary>
public sealed partial record UpdateManifest(string Product, UpdateVersion Version, string Platform)
{
    public static bool TryParse(string comment, out UpdateManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(comment);
        manifest = null!;
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var field in comment.Split(' '))
        {
            var match = Field().Match(field);
            if (!match.Success || !fields.TryAdd(match.Groups[1].Value, match.Groups[2].Value))
            {
                return false;
            }
        }

        if (fields.Count != 3
            || !fields.TryGetValue("product", out var product) || !Name().IsMatch(product)
            || !fields.TryGetValue("rid", out var rid) || !Name().IsMatch(rid)
            || !fields.TryGetValue("version", out var text) || !UpdateVersion.TryParse(text, out var version))
        {
            return false;
        }

        manifest = new UpdateManifest(product, version, rid);
        return true;
    }

    [GeneratedRegex("^(product|version|rid)=([^ =]+)$")]
    private static partial Regex Field();

    // The brand's serviceName (^[a-z][a-z0-9-]{1,40}$) and a runtime identifier (linux-x64, win-x64...).
    [GeneratedRegex("^[a-z][a-z0-9-]{1,40}$")]
    private static partial Regex Name();
}

/// <summary>A release version <c>X.Y.Z</c> (no leading zero, no suffix).</summary>
public sealed partial record UpdateVersion(int Major, int Minor, int Patch)
{
    public static bool TryParse(string text, out UpdateVersion version)
    {
        ArgumentNullException.ThrowIfNull(text);
        version = null!;
        var match = Strict().Match(text);
        if (!match.Success)
        {
            return false;
        }

        version = new UpdateVersion(Part(match, 1), Part(match, 2), Part(match, 3));
        return true;
    }

    /// <summary>The running agent's version, compared on its numbers only (<c>1.2.3-beta+abc</c> counts as 1.2.3).</summary>
    public static UpdateVersion ParseRunning(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var match = Leading().Match(text);
        if (!match.Success)
        {
            throw new ArgumentException("The running agent version does not start with X.Y.Z.", nameof(text));
        }

        return new UpdateVersion(Part(match, 1), Part(match, 2), Part(match, 3));
    }

    public bool IsNewerThan(UpdateVersion other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return (Major, Minor, Patch).CompareTo((other.Major, other.Minor, other.Patch)) > 0;
    }

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}.{Patch}");

    private static int Part(Match match, int group) => int.Parse(match.Groups[group].Value, NumberStyles.None, CultureInfo.InvariantCulture);

    [GeneratedRegex("^(0|[1-9][0-9]{0,8})\\.(0|[1-9][0-9]{0,8})\\.(0|[1-9][0-9]{0,8})$")]
    private static partial Regex Strict();

    [GeneratedRegex("^([0-9]{1,9})\\.([0-9]{1,9})\\.([0-9]{1,9})(?:$|[-+])")]
    private static partial Regex Leading();
}
