using System.Buffers.Text;
using System.Text;

namespace BackupHub.Agent.Browsing;

/// <summary>
/// The position of an entry in a listing: directories (rank 0) before the rest (rank 1), then by name ignoring case,
/// then by exact name, a total order. The page token is the key of the last entry sent: the agent keeps no state, and a
/// folder that changes between two pages neither repeats nor skips the entries that stay.
/// </summary>
public readonly record struct EntryKey(int Rank, string Name) : IComparable<EntryKey>
{
    public const int MaxTokenLength = 2048;

    private const char Version = '1';

    public int CompareTo(EntryKey other)
    {
        var byRank = Rank.CompareTo(other.Rank);
        if (byRank != 0)
        {
            return byRank;
        }

        var byName = string.Compare(Name, other.Name, StringComparison.OrdinalIgnoreCase);
        return byName != 0 ? byName : string.CompareOrdinal(Name, other.Name);
    }

    public static bool operator <(EntryKey left, EntryKey right) => left.CompareTo(right) < 0;

    public static bool operator >(EntryKey left, EntryKey right) => left.CompareTo(right) > 0;

    public static bool operator <=(EntryKey left, EntryKey right) => left.CompareTo(right) <= 0;

    public static bool operator >=(EntryKey left, EntryKey right) => left.CompareTo(right) >= 0;

    public string ToToken() => Base64Url.EncodeToString(Encoding.UTF8.GetBytes($"{Version}{Rank}{Name}"));

    /// <summary>Reads a token made by <see cref="ToToken"/>; anything else (altered, truncated, too long) is refused.</summary>
    public static bool TryParseToken(string token, out EntryKey key)
    {
        key = default;
        if (string.IsNullOrEmpty(token) || token.Length > MaxTokenLength)
        {
            return false;
        }

        byte[] bytes;
        try
        {
            bytes = Base64Url.DecodeFromChars(token);
        }
        catch (FormatException)
        {
            return false;
        }

        string text;
        try
        {
            text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }

        if (text.Length < 3 || text[0] != Version || text[1] is not ('0' or '1'))
        {
            return false;
        }

        var name = text[2..];
        if (name.Contains('\0', StringComparison.Ordinal) || name.Contains('/', StringComparison.Ordinal)
            || (OperatingSystem.IsWindows() && name.Contains('\\', StringComparison.Ordinal)))
        {
            return false;
        }

        // Canonical encoding only, so that a token has one spelling.
        if (!string.Equals(Base64Url.EncodeToString(bytes), token, StringComparison.Ordinal))
        {
            return false;
        }

        key = new EntryKey(text[1] - '0', name);
        return true;
    }
}
