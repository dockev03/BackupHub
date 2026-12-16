using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using BackupHub.Infrastructure.Tls;

namespace BackupHub.Infrastructure.Pki;

/// <summary>
/// Certificates that protect the server's private key files at rest (SECURITY.md S3, S5): the Data Protection key ring
/// certificate, kept outside the data volume. <see cref="Previous"/> only decrypts (rotation).
/// </summary>
public sealed record KeyWrapCertificates(X509Certificate2 Current, X509Certificate2? Previous);

/// <summary>How a key file was found when it was loaded.</summary>
internal enum KeyFileState
{
    /// <summary>Encrypted with the current certificate: nothing done.</summary>
    Protected,

    /// <summary>Found in clear and encrypted in place (first start after the upgrade).</summary>
    Encrypted,

    /// <summary>Encrypted with the previous certificate and re-encrypted with the current one.</summary>
    Reencrypted,

    /// <summary>In clear and no certificate configured (development only).</summary>
    Unprotected,
}

/// <summary>
/// A private key file encrypted with a key ring certificate. One file holds two PEM blocks, so that it is always
/// replaced atomically: a standard PKCS#8 <c>ENCRYPTED PRIVATE KEY</c> (PBES2, AES-256-CBC, PBKDF2-SHA256) whose
/// password is random, and a <c>WRAPPED KEY PASSWORD</c> block: version byte, SHA-256 of the certificate, then that
/// password encrypted with the certificate's RSA key (OAEP SHA-256). The key can be recovered with openssl alone
/// (docs/DEPLOYMENT.md).
/// </summary>
internal static class ProtectedKeyFile
{
    internal const string EncryptedKeyLabel = "ENCRYPTED PRIVATE KEY";
    internal const string PlainKeyLabel = "PRIVATE KEY";
    internal const string WrapLabel = "WRAPPED KEY PASSWORD";

    private const byte WrapVersion = 1;
    private const int HashLength = 32;
    private const int PasswordBytes = 32;

    // The password is random (256 bits): the iteration count only has to be valid, not slow.
    private static readonly PbeParameters Pbe = new(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 100_000);

    /// <summary>
    /// Loads the key, encrypting it in place when it is in clear and re-encrypting it when it uses the previous
    /// certificate. Throws <see cref="InvalidOperationException"/> when it cannot be decrypted: the file is never replaced then.
    /// </summary>
    public static ECDsa Load(string path, KeyWrapCertificates? certificates, out KeyFileState state)
    {
        var text = File.ReadAllText(path);
        var name = Path.GetFileName(path);
        var blocks = ReadBlocks(text);
        if (blocks.TryGetValue(PlainKeyLabel, out var plain))
        {
            var key = ImportPlain(plain, name);
            if (certificates is null)
            {
                state = KeyFileState.Unprotected;
                return key;
            }

            Save(path, key, certificates);
            state = KeyFileState.Encrypted;
            return key;
        }

        if (!blocks.TryGetValue(EncryptedKeyLabel, out var encrypted) || !blocks.TryGetValue(WrapLabel, out var wrap))
        {
            throw new InvalidOperationException($"The private key '{name}' is incomplete or unreadable: restore it from a backup.");
        }

        if (certificates is null)
        {
            throw new InvalidOperationException(
                $"The private key '{name}' is encrypted but no key ring certificate is configured: set BackupHub:DataProtection:CertificatePath (docs/DEPLOYMENT.md).");
        }

        var (hash, wrappedPassword) = ParseWrap(wrap, name);
        var certificate = Matching(certificates.Current, hash) ?? Matching(certificates.Previous, hash)
            ?? throw new InvalidOperationException(
                $"The private key '{name}' is encrypted with a certificate that is not configured (SHA-256 {Convert.ToHexString(hash)}): "
                + "set it as BackupHub:DataProtection:PreviousCertificatePath during a rotation.");

        var decrypted = Decrypt(encrypted, wrappedPassword, certificate, name);
        if (ReferenceEquals(certificate, certificates.Current))
        {
            state = KeyFileState.Protected;
            return decrypted;
        }

        Save(path, decrypted, certificates);
        state = KeyFileState.Reencrypted;
        return decrypted;
    }

    /// <summary>
    /// Writes the key, encrypted with the current certificate when there is one, through a temporary file that replaces
    /// <paramref name="path"/> only once its content has been read back and matched.
    /// </summary>
    public static void Save(string path, ECDsa key, KeyWrapCertificates? certificates)
    {
        string content;
        if (certificates is null)
        {
            content = key.ExportPkcs8PrivateKeyPem();
        }
        else
        {
            var password = Convert.ToBase64String(RandomNumberGenerator.GetBytes(PasswordBytes));
            var encrypted = key.ExportEncryptedPkcs8PrivateKey(password.AsSpan(), Pbe);
            var wrap = Wrap(certificates.Current, Encoding.ASCII.GetBytes(password));
            content = new string(PemEncoding.Write(EncryptedKeyLabel, encrypted)) + "\n" + new string(PemEncoding.Write(WrapLabel, wrap)) + "\n";

            using var check = Decrypt(encrypted, wrap.AsSpan(1 + HashLength).ToArray(), certificates.Current, Path.GetFileName(path));
            if (!check.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(key.ExportSubjectPublicKeyInfo()))
            {
                throw new InvalidOperationException($"The private key '{Path.GetFileName(path)}' could not be encrypted reliably: it was left unchanged.");
            }
        }

        PrivateFiles.WriteAtomically(path, content);
    }

    private static byte[] Wrap(X509Certificate2 certificate, byte[] password)
    {
        using var rsa = certificate.GetRSAPublicKey() ?? throw new InvalidOperationException("The key ring certificate has no RSA key.");
        var wrapped = rsa.Encrypt(password, RSAEncryptionPadding.OaepSHA256);
        var result = new byte[1 + HashLength + wrapped.Length];
        result[0] = WrapVersion;
        certificate.GetCertHash(HashAlgorithmName.SHA256).CopyTo(result, 1);
        wrapped.CopyTo(result, 1 + HashLength);
        return result;
    }

    private static (byte[] Hash, byte[] WrappedPassword) ParseWrap(byte[] wrap, string name)
    {
        if (wrap.Length <= 1 + HashLength || wrap[0] != WrapVersion)
        {
            throw new InvalidOperationException($"The private key '{name}' has an unknown or damaged password block: restore it from a backup.");
        }

        return (wrap[1..(1 + HashLength)], wrap[(1 + HashLength)..]);
    }

    private static X509Certificate2? Matching(X509Certificate2? certificate, byte[] hash) =>
        certificate is not null && certificate.GetCertHash(HashAlgorithmName.SHA256).AsSpan().SequenceEqual(hash) ? certificate : null;

    private static ECDsa Decrypt(byte[] encrypted, byte[] wrappedPassword, X509Certificate2 certificate, string name)
    {
        using var rsa = certificate.GetRSAPrivateKey()
            ?? throw new InvalidOperationException("The key ring certificate has no RSA private key.");
        var key = ECDsa.Create();
        try
        {
            var password = rsa.Decrypt(wrappedPassword, RSAEncryptionPadding.OaepSHA256);
            key.ImportEncryptedPkcs8PrivateKey(Encoding.ASCII.GetString(password).AsSpan(), encrypted, out var read);
            if (read != encrypted.Length)
            {
                throw new CryptographicException();
            }

            return key;
        }
        catch (CryptographicException)
        {
            key.Dispose();
            // Never the password or the key material.
            throw new InvalidOperationException($"The private key '{name}' cannot be decrypted with the key ring certificate: restore it from a backup.");
        }
    }

    private static ECDsa ImportPlain(byte[] der, string name)
    {
        var key = ECDsa.Create();
        try
        {
            key.ImportPkcs8PrivateKey(der, out var read);
            if (read != der.Length)
            {
                throw new CryptographicException();
            }

            return key;
        }
        catch (CryptographicException)
        {
            key.Dispose();
            throw new InvalidOperationException($"The private key '{name}' is not a valid ECDSA key: restore it from a backup.");
        }
    }

    private static Dictionary<string, byte[]> ReadBlocks(string text)
    {
        var blocks = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var rest = text.AsSpan();
        while (PemEncoding.TryFind(rest, out var fields))
        {
            var label = rest[fields.Label].ToString();
            // The first block of a label wins; anything else in the file is ignored.
            blocks.TryAdd(label, Convert.FromBase64String(rest[fields.Base64Data].ToString()));
            rest = rest[fields.Location.End..];
        }

        return blocks;
    }
}
