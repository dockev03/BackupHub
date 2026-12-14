using System.Buffers.Binary;
using System.Text;
using BackupHub.Application.Configuration;
using BackupHub.Infrastructure.Configuration;

namespace BackupHub.Server.IntegrationTests;

/// <summary>
/// Phase 10, sub-step 10a-2: the encrypted configuration file (F45, ADR-0017). Argon2id runs at its lowest accepted
/// cost here; the format, the bounds and the authentication are the production ones.
/// </summary>
public sealed class ConfigurationFileCodecTests
{
    private const string Passphrase = "correct horse battery staple";
    private static readonly KdfParameters Fast = new(KdfParameters.MinMemoryKiB, 1, 1);
    private static readonly byte[] Content = Encoding.UTF8.GetBytes("""{"schemaVersion":1,"jobs":[{"name":"Documents"}]}""");

    [Fact]
    public void ARoundTrip_GivesTheContentAndTheFlags()
    {
        var file = ConfigurationFileCodec.Encrypt(Content, Passphrase, includesSecrets: true, Fast);

        var content = ConfigurationFileCodec.Decrypt(file, Passphrase, out var header);

        content.Should().Equal(Content);
        header.IncludesSecrets.Should().BeTrue();
        header.FormatVersion.Should().Be(1);
        header.Kdf.Should().Be(Fast);
        file.AsSpan(0, 4).ToArray().Should().Equal("BHCF"u8.ToArray());
    }

    [Fact]
    public void TheDefaultCost_IsWrittenInTheHeader()
    {
        var file = ConfigurationFileCodec.Encrypt(Content, Passphrase, includesSecrets: false);

        var header = ConfigurationFileCodec.ReadHeader(file);

        header.Kdf.Should().Be(new KdfParameters(64 * 1024, 3, 4));
        header.IncludesSecrets.Should().BeFalse();
    }

    [Fact]
    public void TheContent_IsNotInClear_AndEachExportHasItsOwnSaltAndNonce()
    {
        var first = ConfigurationFileCodec.Encrypt(Content, Passphrase, false, Fast);
        var second = ConfigurationFileCodec.Encrypt(Content, Passphrase, false, Fast);

        Encoding.UTF8.GetString(first).Should().NotContain("Documents");
        first.AsSpan(16, 16).ToArray().Should().NotEqual(second.AsSpan(16, 16).ToArray(), "the salt is random");
        first.AsSpan(32, 12).ToArray().Should().NotEqual(second.AsSpan(32, 12).ToArray(), "the nonce is random");
    }

    [Fact]
    public void AWrongPassphrase_IsRefused()
    {
        var file = ConfigurationFileCodec.Encrypt(Content, Passphrase, false, Fast);

        var act = () => ConfigurationFileCodec.Decrypt(file, "correct horse battery stapler", out _);

        act.Should().Throw<ConfigurationFileException>().Which.Outcome.Should().Be(ConfigurationOutcome.WrongPassphraseOrAltered);
    }

    [Fact]
    public void APassphraseWithAccents_IsReadAsUtf8()
    {
        var file = ConfigurationFileCodec.Encrypt(Content, "phrase de passe \u00e9t\u00e9", false, Fast);

        ConfigurationFileCodec.Decrypt(file, "phrase de passe \u00e9t\u00e9", out _).Should().Equal(Content);
        var other = () => ConfigurationFileCodec.Decrypt(file, "phrase de passe ete", out _);
        other.Should().Throw<ConfigurationFileException>();
    }

    [Theory]
    [InlineData(15)] // the secrets flag
    [InlineData(20)] // the salt
    [InlineData(40)] // the nonce
    [InlineData(50)] // the ciphertext
    [InlineData(-1)] // the tag
    public void AnyAlteredByte_IsRefused(int index)
    {
        var file = ConfigurationFileCodec.Encrypt(Content, Passphrase, false, Fast);
        file[index < 0 ? file.Length + index : index] ^= 0x01;

        var act = () => ConfigurationFileCodec.Decrypt(file, Passphrase, out _);

        act.Should().Throw<ConfigurationFileException>().Which.Outcome.Should().Be(ConfigurationOutcome.WrongPassphraseOrAltered);
    }

    [Fact]
    public void AnAlteredCost_IsRefusedByTheTag()
    {
        var file = ConfigurationFileCodec.Encrypt(Content, Passphrase, false, Fast);
        BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(10), 2);

        var act = () => ConfigurationFileCodec.Decrypt(file, Passphrase, out _);

        act.Should().Throw<ConfigurationFileException>().Which.Outcome.Should().Be(ConfigurationOutcome.WrongPassphraseOrAltered);
    }

    [Fact]
    public void ATruncatedFile_IsRefused()
    {
        var file = ConfigurationFileCodec.Encrypt(Content, Passphrase, false, Fast);

        var shortened = () => ConfigurationFileCodec.Decrypt(file.AsSpan(0, file.Length - 1), Passphrase, out _);
        var headerOnly = () => ConfigurationFileCodec.Decrypt(file.AsSpan(0, 30), Passphrase, out _);

        shortened.Should().Throw<ConfigurationFileException>().Which.Outcome.Should().Be(ConfigurationOutcome.WrongPassphraseOrAltered);
        headerOnly.Should().Throw<ConfigurationFileException>().Which.Outcome.Should().Be(ConfigurationOutcome.InvalidFile);
    }

    [Fact]
    public void AnUnknownVersion_IsRefused_BeforeAnyDerivation()
    {
        var file = ConfigurationFileCodec.Encrypt(Content, Passphrase, false, Fast);
        file[4] = 2;

        var act = () => ConfigurationFileCodec.ReadHeader(file);

        act.Should().Throw<ConfigurationFileException>().Which.Outcome.Should().Be(ConfigurationOutcome.UnsupportedVersion);
    }

    [Fact]
    public void SomethingElse_IsNotAConfigurationFile()
    {
        var act = () => ConfigurationFileCodec.ReadHeader(Encoding.UTF8.GetBytes("{\"jobs\":[]}"));

        act.Should().Throw<ConfigurationFileException>().Which.Outcome.Should().Be(ConfigurationOutcome.InvalidFile);
    }

    [Theory]
    [InlineData(1024 * 1024, 3, 4)] // 1 GiB of memory
    [InlineData(64 * 1024, 1000, 4)] // a thousand passes
    [InlineData(64 * 1024, 3, 200)] // 200 lanes
    [InlineData(1024, 3, 4)] // below the floor
    [InlineData(64 * 1024, 0, 4)]
    public void ACostOutOfBounds_IsRefused_WithoutDerivingAnything(int memory, int iterations, int parallelism)
    {
        var file = ConfigurationFileCodec.Encrypt(Content, Passphrase, false, Fast);
        BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(6), (uint)memory);
        BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(10), (uint)iterations);
        file[14] = (byte)parallelism;

        var act = () => ConfigurationFileCodec.ReadHeader(file);

        act.Should().Throw<ConfigurationFileException>().Which.Outcome.Should().Be(ConfigurationOutcome.InvalidFile);
    }

    [Fact]
    public void AnUnknownFlag_IsRefused()
    {
        var file = ConfigurationFileCodec.Encrypt(Content, Passphrase, false, Fast);
        file[15] = 0x80;

        var act = () => ConfigurationFileCodec.ReadHeader(file);

        act.Should().Throw<ConfigurationFileException>().Which.Outcome.Should().Be(ConfigurationOutcome.InvalidFile);
    }

    [Fact]
    public void ATooLargeFile_IsRefused()
    {
        var file = new byte[ConfigurationFileCodec.MaxFileBytes + 1];
        "BHCF"u8.CopyTo(file);
        file[4] = 1;

        var act = () => ConfigurationFileCodec.ReadHeader(file);

        act.Should().Throw<ConfigurationFileException>().Which.Outcome.Should().Be(ConfigurationOutcome.TooLarge);
    }

    [Fact]
    public void ACompressionBomb_IsRefused()
    {
        // 65 MiB of zeros compress to a few dozen KiB: the decompression stops at the bound.
        var file = ConfigurationFileCodec.Encrypt(new byte[ConfigurationFileCodec.MaxContentBytes + 1024 * 1024], Passphrase, false, Fast);
        file.Length.Should().BeLessThan(1024 * 1024);

        var act = () => ConfigurationFileCodec.Decrypt(file, Passphrase, out _);

        act.Should().Throw<ConfigurationFileException>().Which.Outcome.Should().Be(ConfigurationOutcome.TooLarge);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("eleven char")]
    [InlineData("twelve chars\u0007")]
    public void AWeakOrInvalidPassphrase_IsRefused(string? passphrase) =>
        ConfigurationFileCodec.TryValidatePassphrase(passphrase, out _).Should().BeFalse();

    [Fact]
    public void ALongPassphrase_IsAccepted_UpToTheMaximum()
    {
        ConfigurationFileCodec.TryValidatePassphrase("twelve chars", out _).Should().BeTrue();
        ConfigurationFileCodec.TryValidatePassphrase(new string('a', 1024), out _).Should().BeTrue();
        ConfigurationFileCodec.TryValidatePassphrase(new string('a', 1025), out _).Should().BeFalse();
    }
}
