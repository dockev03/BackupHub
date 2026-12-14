using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace BackupHub.Agent.Tests.Updates;

/// <summary>
/// A minisign key pair made for a test, writing what <c>minisign -G</c> and <c>minisign -S</c> would: the public key line
/// <c>base64("Ed" || key id || key)</c> and the four-line signature file of a pre-hashed (BLAKE2b-512) signature.
/// </summary>
internal sealed class MinisignTestKey
{
    private readonly Ed25519PrivateKeyParameters _secret;

    public MinisignTestKey()
    {
        _secret = new Ed25519PrivateKeyParameters(RandomNumberGenerator.GetBytes(32));
        KeyId = RandomNumberGenerator.GetBytes(8);
    }

    public byte[] KeyId { get; }

    public string PublicKey => Convert.ToBase64String([.. "Ed"u8, .. KeyId, .. _secret.GeneratePublicKey().GetEncoded()]);

    /// <summary>Signs <paramref name="package"/> with <paramref name="trustedComment"/>; <paramref name="algorithm"/> "Ed" signs the bytes themselves (legacy).</summary>
    public string Sign(byte[] package, string trustedComment, string algorithm = "ED", byte[]? keyId = null)
    {
        var message = algorithm == "ED" ? Blake2b512(package) : package;
        var signature = SignBytes(message);
        var global = SignBytes([.. signature, .. Encoding.UTF8.GetBytes(trustedComment)]);
        return "untrusted comment: signature from minisign secret key\n"
            + Convert.ToBase64String([.. Encoding.ASCII.GetBytes(algorithm), .. keyId ?? KeyId, .. signature]) + "\n"
            + "trusted comment: " + trustedComment + "\n"
            + Convert.ToBase64String(global) + "\n";
    }

    private byte[] SignBytes(byte[] message)
    {
        var signer = new Ed25519Signer();
        signer.Init(true, _secret);
        signer.BlockUpdate(message, 0, message.Length);
        return signer.GenerateSignature();
    }

    private static byte[] Blake2b512(byte[] data)
    {
        var digest = new Blake2bDigest(512);
        digest.BlockUpdate(data, 0, data.Length);
        var hash = new byte[64];
        digest.DoFinal(hash, 0);
        return hash;
    }
}
