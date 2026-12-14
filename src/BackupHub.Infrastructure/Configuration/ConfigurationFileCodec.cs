using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using BackupHub.Application.Configuration;
using Org.BouncyCastle.Crypto.Generators;
using BcArgon2 = Org.BouncyCastle.Crypto.Parameters.Argon2Parameters;

namespace BackupHub.Infrastructure.Configuration;

/// <summary>The cost of the Argon2id derivation. Written in the header; read only within fixed bounds.</summary>
internal sealed record KdfParameters(int MemoryKiB, int Iterations, int Parallelism)
{
    /// <summary>RFC 9106, second recommended option: 64 MiB, 3 passes, 4 lanes.</summary>
    public static readonly KdfParameters Default = new(64 * 1024, 3, 4);

    /// <summary>OWASP's floor (19 MiB) to 256 MiB: a forged file cannot make the server spend more.</summary>
    public const int MinMemoryKiB = 19 * 1024;
    public const int MaxMemoryKiB = 256 * 1024;
    public const int MaxIterations = 10;
    public const int MaxParallelism = 8;

    public bool IsWithinBounds =>
        MemoryKiB is >= MinMemoryKiB and <= MaxMemoryKiB
        && Iterations is >= 1 and <= MaxIterations
        && Parallelism is >= 1 and <= MaxParallelism
        && MemoryKiB >= 8 * Parallelism;
}

/// <summary>The clear header of a file: authenticated with the content (AES-GCM associated data).</summary>
internal sealed record ConfigurationFileHeader(byte FormatVersion, KdfParameters Kdf, bool IncludesSecrets);

internal sealed class ConfigurationFileException(ConfigurationOutcome outcome)
    : Exception($"Configuration file refused: {outcome}.")
{
    public ConfigurationOutcome Outcome { get; } = outcome;
}

/// <summary>
/// The encrypted configuration file (F45, ADR-0017): <c>BHCF</c>, format version, KDF identifier, Argon2id memory
/// (KiB, uint32 big-endian), passes (uint32), lanes (byte), flags (bit 0: secrets), salt (16 bytes), nonce (12 bytes),
/// then the AES-256-GCM ciphertext of the gzip-compressed JSON and its 16-byte tag. The key is Argon2id (v1.3) of the
/// passphrase (UTF-8 as typed: the server runs without ICU, hence no Unicode normalization) and the salt; the whole
/// header is the associated data, so no byte of it can change unnoticed. A wrong passphrase and an altered file give
/// the same refusal.
/// </summary>
internal static class ConfigurationFileCodec
{
    public const byte FormatVersion = 1;
    public const byte KdfArgon2id = 1;
    public const int SaltLength = 16;
    public const int NonceLength = 12;
    public const int TagLength = 16;
    public const int KeyLength = 32;
    public const int HeaderLength = 4 + 1 + 1 + 4 + 4 + 1 + 1 + SaltLength + NonceLength;
    public const int MaxFileBytes = ConfigurationLimits.MaxFileBytes;
    public const int MaxContentBytes = 64 * 1024 * 1024;
    public const int PassphraseMinLength = ConfigurationLimits.PassphraseMinLength;
    public const int PassphraseMaxLength = ConfigurationLimits.PassphraseMaxLength;
    private const byte SecretsFlag = 0x01;

    private static ReadOnlySpan<byte> Magic => "BHCF"u8;

    /// <summary>12 to 1024 characters, without control characters; refused otherwise.</summary>
    public static bool TryValidatePassphrase(string? passphrase, out string error)
    {
        if (passphrase is null || passphrase.Length < PassphraseMinLength || passphrase.Length > PassphraseMaxLength)
        {
            error = $"Between {PassphraseMinLength} and {PassphraseMaxLength} characters.";
            return false;
        }

        if (passphrase.Any(char.IsControl))
        {
            error = "No control characters.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    public static byte[] Encrypt(ReadOnlySpan<byte> content, string passphrase, bool includesSecrets, KdfParameters? kdf = null)
    {
        kdf ??= KdfParameters.Default;
        if (!kdf.IsWithinBounds)
        {
            throw new ArgumentOutOfRangeException(nameof(kdf), "Argon2id parameters out of bounds.");
        }

        var compressed = Compress(content);
        var file = new byte[HeaderLength + compressed.Length + TagLength];
        var header = file.AsSpan(0, HeaderLength);
        Magic.CopyTo(header);
        header[4] = FormatVersion;
        header[5] = KdfArgon2id;
        BinaryPrimitives.WriteUInt32BigEndian(header[6..], (uint)kdf.MemoryKiB);
        BinaryPrimitives.WriteUInt32BigEndian(header[10..], (uint)kdf.Iterations);
        header[14] = (byte)kdf.Parallelism;
        header[15] = includesSecrets ? SecretsFlag : (byte)0;
        var salt = header.Slice(16, SaltLength);
        var nonce = header.Slice(16 + SaltLength, NonceLength);
        RandomNumberGenerator.Fill(salt);
        RandomNumberGenerator.Fill(nonce);

        var key = DeriveKey(passphrase, salt, kdf);
        try
        {
            using var aes = new AesGcm(key, TagLength);
            aes.Encrypt(
                nonce,
                compressed,
                file.AsSpan(HeaderLength, compressed.Length),
                file.AsSpan(HeaderLength + compressed.Length, TagLength),
                header);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(compressed);
        }

        return file;
    }

    /// <summary>Reads the clear header without the passphrase: format, bounds and flags, before any costly derivation.</summary>
    /// <exception cref="ConfigurationFileException">Not a configuration file, unknown version, or out-of-bounds parameters.</exception>
    public static ConfigurationFileHeader ReadHeader(ReadOnlySpan<byte> file)
    {
        if (file.Length > MaxFileBytes)
        {
            throw new ConfigurationFileException(ConfigurationOutcome.TooLarge);
        }

        if (file.Length < 5 || !file[..4].SequenceEqual(Magic))
        {
            throw new ConfigurationFileException(ConfigurationOutcome.InvalidFile);
        }

        if (file[4] != FormatVersion)
        {
            throw new ConfigurationFileException(ConfigurationOutcome.UnsupportedVersion);
        }

        if (file.Length < HeaderLength + TagLength || file[5] != KdfArgon2id || (file[15] & ~SecretsFlag) != 0)
        {
            throw new ConfigurationFileException(ConfigurationOutcome.InvalidFile);
        }

        var memory = BinaryPrimitives.ReadUInt32BigEndian(file[6..]);
        var iterations = BinaryPrimitives.ReadUInt32BigEndian(file[10..]);
        if (memory > KdfParameters.MaxMemoryKiB || iterations > KdfParameters.MaxIterations)
        {
            throw new ConfigurationFileException(ConfigurationOutcome.InvalidFile);
        }

        var kdf = new KdfParameters((int)memory, (int)iterations, file[14]);
        return kdf.IsWithinBounds
            ? new ConfigurationFileHeader(file[4], kdf, (file[15] & SecretsFlag) != 0)
            : throw new ConfigurationFileException(ConfigurationOutcome.InvalidFile);
    }

    /// <summary>The decompressed content (UTF-8 JSON), after checking the tag over the header and the ciphertext.</summary>
    /// <exception cref="ConfigurationFileException">See <see cref="ReadHeader"/>; wrong passphrase or altered file; content too large.</exception>
    public static byte[] Decrypt(ReadOnlySpan<byte> file, string passphrase, out ConfigurationFileHeader header)
    {
        header = ReadHeader(file);
        var headerBytes = file[..HeaderLength];
        var salt = headerBytes.Slice(16, SaltLength);
        var nonce = headerBytes.Slice(16 + SaltLength, NonceLength);
        var ciphertext = file[HeaderLength..^TagLength];
        var tag = file[^TagLength..];
        var compressed = new byte[ciphertext.Length];
        var key = DeriveKey(passphrase, salt, header.Kdf);
        try
        {
            using var aes = new AesGcm(key, TagLength);
            aes.Decrypt(nonce, ciphertext, tag, compressed, headerBytes);
        }
        catch (AuthenticationTagMismatchException)
        {
            throw new ConfigurationFileException(ConfigurationOutcome.WrongPassphraseOrAltered);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }

        try
        {
            return Decompress(compressed);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(compressed);
        }
    }

    private static byte[] DeriveKey(string passphrase, ReadOnlySpan<byte> salt, KdfParameters kdf)
    {
        ArgumentNullException.ThrowIfNull(passphrase);
        var password = Encoding.UTF8.GetBytes(passphrase);
        try
        {
            var parameters = new BcArgon2.Builder(BcArgon2.Argon2id)
                .WithVersion(BcArgon2.Version13)
                .WithSalt(salt.ToArray())
                .WithMemoryAsKB(kdf.MemoryKiB)
                .WithIterations(kdf.Iterations)
                .WithParallelism(kdf.Parallelism)
                .Build();
            var generator = new Argon2BytesGenerator();
            generator.Init(parameters);
            var key = new byte[KeyLength];
            generator.GenerateBytes(password, key);
            return key;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(password);
        }
    }

    private static byte[] Compress(ReadOnlySpan<byte> content)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.Write(content);
        }

        return output.ToArray();
    }

    /// <summary>At most <see cref="MaxContentBytes"/>: a small file cannot inflate into a huge one.</summary>
    private static byte[] Decompress(byte[] compressed)
    {
        try
        {
            using var input = new MemoryStream(compressed, writable: false);
            using var gzip = new GZipStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            var buffer = new byte[81920];
            int read;
            while ((read = gzip.Read(buffer)) > 0)
            {
                if (output.Length + read > MaxContentBytes)
                {
                    throw new ConfigurationFileException(ConfigurationOutcome.TooLarge);
                }

                output.Write(buffer, 0, read);
            }

            return output.ToArray();
        }
        catch (InvalidDataException)
        {
            throw new ConfigurationFileException(ConfigurationOutcome.InvalidFile);
        }
    }
}
