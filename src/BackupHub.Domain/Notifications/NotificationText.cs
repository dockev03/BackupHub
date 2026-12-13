using System.Text;
using System.Text.RegularExpressions;

namespace BackupHub.Domain.Notifications;

/// <summary>
/// Cleans a text that came from an agent or a tool before it goes into a notification (S12: no raw error message): control
/// characters out, the credentials of a URL, the values of <c>password=</c>, <c>token=</c>, <c>secret=</c> or an
/// <c>Authorization</c> header and the long runs that look like keys masked, length bounded.
/// </summary>
public static partial class NotificationText
{
    public const int MaxLength = 300;
    public const string Mask = "***";

    public static string? Clean(string? value, int maxLength = MaxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var text = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            text.Append(char.IsControl(c) ? ' ' : c);
        }

        var cleaned = text.ToString();
        cleaned = UrlCredentials().Replace(cleaned, "${scheme}" + Mask + "@");
        cleaned = Assignment().Replace(cleaned, "${name}${sep}" + Mask);
        cleaned = Authorization().Replace(cleaned, "${name}" + Mask);
        cleaned = LongToken().Replace(cleaned, Mask);
        cleaned = Spaces().Replace(cleaned, " ").Trim();
        return cleaned.Length <= maxLength ? cleaned : cleaned[..(maxLength - 3)].TrimEnd() + "...";
    }

    [GeneratedRegex(@"(?<scheme>[a-zA-Z][a-zA-Z0-9+.-]*://)[^/\s@]+@")]
    private static partial Regex UrlCredentials();

    [GeneratedRegex(@"(?<name>\b[\w.-]*(?:password|passwd|pwd|token|secret|api[_-]?key|access[_-]?key|private[_-]?key)\w*)(?<sep>\s*[:=]\s*)(?:""[^""]*""|'[^']*'|\S+)", RegexOptions.IgnoreCase)]
    private static partial Regex Assignment();

    [GeneratedRegex(@"(?<name>\b(?:authorization\s*:?\s+(?:(?:bearer|basic)\s+)?|(?:bearer|basic)\s+))\S+", RegexOptions.IgnoreCase)]
    private static partial Regex Authorization();

    // A key, a token or a hash: 32 characters or more of one word, with at least a digit (a path keeps its slashes).
    [GeneratedRegex(@"(?=[A-Za-z+_=-]*[0-9])[A-Za-z0-9+_=-]{32,}")]
    private static partial Regex LongToken();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex Spaces();
}
