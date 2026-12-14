using System.Text.RegularExpressions;

namespace BackupHub.Agent.Updates;

/// <summary>
/// A minisign public key (F41, ADR-0011): the line <c>base64("Ed" || key id (8 bytes) || Ed25519 key (32 bytes))</c> that
/// <c>minisign -G</c> writes on the second line of its <c>.pub</c> file.
/// </summary>
public sealed partial class UpdatePublicKey
{
    public const int KeyIdLength = 8;
    public const int KeyLength = 32;

    private UpdatePublicKey(byte[] keyId, byte[] key)
    {
        KeyId = keyId;
        Key = key;
    }

    public ReadOnlyMemory<byte> KeyId { get; }

    public ReadOnlyMemory<byte> Key { get; }

    public static bool TryParse(string? text, out UpdatePublicKey key)
    {
        key = null!;
        if (text is null || !Line().IsMatch(text))
        {
            return false;
        }

        var bytes = Convert.FromBase64String(text);
        if (bytes[0] != (byte)'E' || bytes[1] != (byte)'d')
        {
            return false;
        }

        key = new UpdatePublicKey(bytes[2..(2 + KeyIdLength)], bytes[(2 + KeyIdLength)..]);
        return true;
    }

    // 42 bytes give 56 base64 characters without padding; "Ed" makes them start with "RW".
    [GeneratedRegex("^RW[A-Za-z0-9+/]{54}$")]
    private static partial Regex Line();
}
