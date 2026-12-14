using System.Buffers;
using System.Security.Cryptography;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace BackupHub.Agent.Updates;

/// <summary>
/// Checks an update package before anything is installed (F41, S11, ADR-0011). The package must carry a minisign
/// signature of a key built into the agent, its signed comment must name this agent's product and platform and a
/// newer version, and its SHA-256 must be the one announced by the server. The cheap checks come first: the package is
/// read only once the signed comment fits, in a single pass for both hashes.
/// </summary>
public sealed class UpdatePackageVerifier(UpdateTrustAnchor anchor)
{
    private const int BufferSize = 81920;

    public async Task<UpdateVerification> VerifyAsync(
        Stream package, string signature, string expectedSha256, UpdateExpectation expected, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentNullException.ThrowIfNull(expected);
        cancellationToken.ThrowIfCancellationRequested();

        if (anchor.Keys.Count == 0)
        {
            return UpdateVerification.Refused(UpdateRejection.NoTrustedKey);
        }

        if (!MinisignSignature.TryParse(signature, out var parsed))
        {
            return UpdateVerification.Refused(UpdateRejection.MalformedSignature);
        }

        if (parsed.Algorithm != MinisignSignature.PrehashedAlgorithm)
        {
            return UpdateVerification.Refused(UpdateRejection.UnsupportedAlgorithm);
        }

        var key = anchor.Find(parsed.KeyId.Span);
        if (key is null)
        {
            return UpdateVerification.Refused(UpdateRejection.UnknownKey);
        }

        if (!VerifyEd25519(key, parsed.SignedComment(), parsed.GlobalSignature.Span))
        {
            return UpdateVerification.Refused(UpdateRejection.InvalidCommentSignature);
        }

        var refusal = Check(parsed.TrustedComment, expected, out var manifest);
        if (refusal != UpdateRejection.None)
        {
            return UpdateVerification.Refused(refusal);
        }

        var announced = ParseSha256(expectedSha256);
        if (announced is null)
        {
            return UpdateVerification.Refused(UpdateRejection.ChecksumMismatch);
        }

        var (sha256, blake2b) = await HashAsync(package, cancellationToken).ConfigureAwait(false);
        if (!CryptographicOperations.FixedTimeEquals(sha256, announced))
        {
            return UpdateVerification.Refused(UpdateRejection.ChecksumMismatch);
        }

        return VerifyEd25519(key, blake2b, parsed.Signature.Span)
            ? new UpdateVerification(UpdateRejection.None, manifest.Version.ToString())
            : UpdateVerification.Refused(UpdateRejection.InvalidSignature);
    }

    private static UpdateRejection Check(string comment, UpdateExpectation expected, out UpdateManifest manifest)
    {
        if (!UpdateManifest.TryParse(comment, out manifest))
        {
            return UpdateRejection.MalformedComment;
        }

        if (!string.Equals(manifest.Product, expected.Product, StringComparison.Ordinal))
        {
            return UpdateRejection.WrongProduct;
        }

        if (!string.Equals(manifest.Platform, expected.Platform, StringComparison.Ordinal))
        {
            return UpdateRejection.WrongPlatform;
        }

        if (!expected.AllowDowngrade && !manifest.Version.IsNewerThan(UpdateVersion.ParseRunning(expected.CurrentVersion)))
        {
            return UpdateRejection.NotNewer;
        }

        return UpdateRejection.None;
    }

    private static byte[]? ParseSha256(string? text)
    {
        if (text is null || text.Length != 64)
        {
            return null;
        }

        try
        {
            return Convert.FromHexString(text);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static async Task<(byte[] Sha256, byte[] Blake2b)> HashAsync(Stream package, CancellationToken cancellationToken)
    {
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var blake2b = new Blake2bDigest(512);
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            int read;
            while ((read = await package.ReadAsync(buffer.AsMemory(0, BufferSize), cancellationToken).ConfigureAwait(false)) > 0)
            {
                sha256.AppendData(buffer, 0, read);
                blake2b.BlockUpdate(buffer, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        var hash = new byte[64];
        blake2b.DoFinal(hash, 0);
        return (sha256.GetHashAndReset(), hash);
    }

    private static bool VerifyEd25519(UpdatePublicKey key, byte[] message, ReadOnlySpan<byte> signature)
    {
        var verifier = new Ed25519Signer();
        verifier.Init(false, new Ed25519PublicKeyParameters(key.Key.Span));
        verifier.BlockUpdate(message, 0, message.Length);
        return verifier.VerifySignature(signature.ToArray());
    }
}
