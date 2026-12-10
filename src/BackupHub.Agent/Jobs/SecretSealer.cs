using System.Runtime.Versioning;
using System.Security.Cryptography;
using BackupHub.Agent.Identity;

namespace BackupHub.Agent.Jobs;

/// <summary>
/// Encrypts what the agent keeps on disk for its offline runs (ADR-0005, SECURITY.md S5). The associated data ties a
/// blob to its use and its owner (a job): a blob moved to another job does not open.
/// </summary>
public interface ISecretSealer
{
    byte[] Seal(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData);

    /// <exception cref="CryptographicException">Altered blob, other associated data, or another key.</exception>
    byte[] Open(ReadOnlySpan<byte> sealedData, ReadOnlySpan<byte> associatedData);

    /// <summary>Forgets the key, if the sealer owns one: every blob sealed so far stops opening.</summary>
    void DestroyKey();

    /// <summary>DPAPI (machine scope) on Windows; elsewhere AES-256-GCM with a key of the agent in its data directory.</summary>
    public static ISecretSealer ForThisMachine(string dataDirectory) =>
        OperatingSystem.IsWindows() ? new DpapiSecretSealer() : new AesGcmSecretSealer(dataDirectory);
}

/// <summary>
/// AES-256-GCM with a random 32-byte key stored in <c>secrets.key</c> (owner-only, like the whole data directory),
/// created at the first use. A blob is <c>nonce (12) | tag (16) | ciphertext</c>, with a random nonce each time.
/// The key sits next to the cache: it protects a copy of the cache file alone, not against root (ADR-0005).
/// </summary>
public sealed class AesGcmSecretSealer(string dataDirectory) : ISecretSealer
{
    public const string KeyFileName = "secrets.key";

    public const int KeySize = 32;

    private const int NonceSize = 12;

    private const int TagSize = 16;

    private readonly Lock _gate = new();
    private byte[]? _key;

    public string KeyPath { get; } = Path.Combine(dataDirectory, KeyFileName);

    public byte[] Seal(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData)
    {
        var result = new byte[NonceSize + TagSize + plaintext.Length];
        var nonce = result.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(Key(create: true)!, TagSize);
        aes.Encrypt(nonce, plaintext, result.AsSpan(NonceSize + TagSize), result.AsSpan(NonceSize, TagSize), associatedData);
        return result;
    }

    public byte[] Open(ReadOnlySpan<byte> sealedData, ReadOnlySpan<byte> associatedData)
    {
        if (sealedData.Length < NonceSize + TagSize || Key(create: false) is not { } key)
        {
            throw new CryptographicException("The sealed data cannot be opened.");
        }

        var plaintext = new byte[sealedData.Length - NonceSize - TagSize];
        using var aes = new AesGcm(key, TagSize);
        aes.Decrypt(sealedData[..NonceSize], sealedData[(NonceSize + TagSize)..], sealedData.Slice(NonceSize, TagSize), plaintext, associatedData);
        return plaintext;
    }

    public void DestroyKey()
    {
        lock (_gate)
        {
            if (_key is not null)
            {
                CryptographicOperations.ZeroMemory(_key);
                _key = null;
            }

            File.Delete(KeyPath);
        }
    }

    /// <summary>The stored key; a missing or malformed one is replaced when <paramref name="create"/> is set.</summary>
    private byte[]? Key(bool create)
    {
        lock (_gate)
        {
            if (_key is not null)
            {
                return _key;
            }

            if (File.Exists(KeyPath))
            {
                var stored = File.ReadAllBytes(KeyPath);
                if (stored.Length == KeySize)
                {
                    return _key = stored;
                }

                CryptographicOperations.ZeroMemory(stored);
            }

            if (!create)
            {
                return null;
            }

            var key = RandomNumberGenerator.GetBytes(KeySize);
            SecureFiles.WriteAtomically(KeyPath, key);
            return _key = key;
        }
    }
}

/// <summary>DPAPI, machine scope: only this machine opens the blobs; the associated data is the DPAPI entropy.</summary>
[SupportedOSPlatform("windows")]
public sealed class DpapiSecretSealer : ISecretSealer
{
    public byte[] Seal(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData)
    {
        var copy = plaintext.ToArray();
        try
        {
            return ProtectedData.Protect(copy, associatedData.ToArray(), DataProtectionScope.LocalMachine);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(copy);
        }
    }

    public byte[] Open(ReadOnlySpan<byte> sealedData, ReadOnlySpan<byte> associatedData) =>
        ProtectedData.Unprotect(sealedData.ToArray(), associatedData.ToArray(), DataProtectionScope.LocalMachine);

    /// <summary>The machine key belongs to Windows: the cache file is deleted instead.</summary>
    public void DestroyKey()
    {
    }
}
