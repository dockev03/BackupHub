using System.Text;

namespace BackupHub.Agent.Updates;

/// <summary>
/// A minisign signature file (<c>minisign -S</c>), four lines:
/// <code>
/// untrusted comment: &lt;free text, not signed&gt;
/// base64(algorithm (2 bytes) || key id (8 bytes) || Ed25519 signature (64 bytes))
/// trusted comment: &lt;text&gt;
/// base64(Ed25519 signature of (signature || trusted comment))
/// </code>
/// Parsing only checks the layout and the sizes; <see cref="UpdatePackageVerifier"/> checks the signatures.
/// </summary>
public sealed class MinisignSignature
{
    /// <summary>Signature of the BLAKE2b-512 hash of the file: the minisign default, the only one accepted.</summary>
    public const string PrehashedAlgorithm = "ED";

    public const int SignatureLength = 64;

    /// <summary>A real file is about 350 bytes; anything far larger is refused before being split.</summary>
    public const int MaxLength = 2048;

    /// <summary>minisign's own limit for a comment.</summary>
    public const int MaxCommentLength = 1024;

    private const string UntrustedPrefix = "untrusted comment: ";
    private const string TrustedPrefix = "trusted comment: ";

    private MinisignSignature(string algorithm, byte[] keyId, byte[] signature, string trustedComment, byte[] globalSignature)
    {
        Algorithm = algorithm;
        KeyId = keyId;
        Signature = signature;
        TrustedComment = trustedComment;
        GlobalSignature = globalSignature;
    }

    public string Algorithm { get; }

    public ReadOnlyMemory<byte> KeyId { get; }

    public ReadOnlyMemory<byte> Signature { get; }

    /// <summary>Printable ASCII and tabs (minisign's default comment has some), so that the signed bytes are exactly the characters read.</summary>
    public string TrustedComment { get; }

    public ReadOnlyMemory<byte> GlobalSignature { get; }

    /// <summary>The bytes the global signature covers: the file signature followed by the trusted comment.</summary>
    public byte[] SignedComment() => [.. Signature.Span, .. Encoding.ASCII.GetBytes(TrustedComment)];

    public static bool TryParse(string? text, out MinisignSignature signature)
    {
        signature = null!;
        if (string.IsNullOrEmpty(text) || text.Length > MaxLength)
        {
            return false;
        }

        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        if (lines.Length == 5 && lines[4].Length == 0)
        {
            lines = lines[..4];
        }

        if (lines.Length != 4
            || !lines[0].StartsWith(UntrustedPrefix, StringComparison.Ordinal)
            || lines[0].Length - UntrustedPrefix.Length > MaxCommentLength
            || !lines[2].StartsWith(TrustedPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var comment = lines[2][TrustedPrefix.Length..];
        if (comment.Length > MaxCommentLength || comment.Any(c => (c < ' ' && c != '\t') || c > '~'))
        {
            return false;
        }

        var packed = FromBase64(lines[1]);
        var global = FromBase64(lines[3]);
        if (packed is null || packed.Length != 2 + UpdatePublicKey.KeyIdLength + SignatureLength
            || global is null || global.Length != SignatureLength)
        {
            return false;
        }

        signature = new MinisignSignature(
            Encoding.ASCII.GetString(packed, 0, 2),
            packed[2..(2 + UpdatePublicKey.KeyIdLength)],
            packed[(2 + UpdatePublicKey.KeyIdLength)..],
            comment,
            global);
        return true;
    }

    private static byte[]? FromBase64(string line)
    {
        var buffer = new byte[line.Length];
        return Convert.TryFromBase64String(line, buffer, out var written) ? buffer[..written] : null;
    }
}
