using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BackupHub.Contracts;
using BackupHub.Infrastructure.Agents;
using BackupHub.Infrastructure.Pki;
using BackupHub.Server.IntegrationTests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BackupHub.Server.IntegrationTests;

/// <summary>
/// SECURITY.md S3/S5: the private keys of the internal CA and of the agents channel are encrypted at rest with the key
/// ring certificate, kept outside the data volume. Reading the volume alone no longer gives a key able to sign agents.
/// </summary>
public sealed class ProtectedKeyFileTests : IDisposable
{
    private static readonly Lazy<X509Certificate2> First = new(() => LoadPfx(TestCertificates.WriteDataProtectionPfx("ring-1")));
    private static readonly Lazy<X509Certificate2> Second = new(() => LoadPfx(TestCertificates.WriteDataProtectionPfx("ring-2")));

    private readonly string _data = Directory.CreateTempSubdirectory("bh-ca-key-").FullName;

    private string CaKey => Path.Combine(_data, "ca", InternalCertificateAuthority.KeyFileName);

    private string ChannelKey => Path.Combine(_data, "agents-tls", AgentChannelCertificateProvider.KeyFileName);

    [Fact]
    public void NewCa_AndChannelKeys_AreWrittenEncrypted_AndReloadWithTheSameCertificates()
    {
        var protection = new KeyWrapCertificates(First.Value, null);
        var (fingerprint, channel) = Start(protection);

        foreach (var path in new[] { CaKey, ChannelKey })
        {
            var content = File.ReadAllText(path);
            content.Should().Contain("-----BEGIN ENCRYPTED PRIVATE KEY-----").And.Contain("-----BEGIN WRAPPED KEY PASSWORD-----");
            content.Should().NotContain("-----BEGIN PRIVATE KEY-----");
            if (!OperatingSystem.IsWindows())
            {
                File.GetUnixFileMode(path).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }

        Directory.EnumerateFiles(_data, "*.tmp", SearchOption.AllDirectories).Should().BeEmpty();
        Start(protection).Should().Be((fingerprint, channel));
    }

    [Fact]
    public void ExistingKeysInClear_AreEncryptedInPlace_AndTheCaDoesNotChange()
    {
        var (fingerprint, channel) = Start(null);
        File.ReadAllText(CaKey).Should().Contain("-----BEGIN PRIVATE KEY-----");
        File.ReadAllText(ChannelKey).Should().Contain("-----BEGIN PRIVATE KEY-----");
        var issuedBefore = IssueAgentCertificate(null);

        Start(new KeyWrapCertificates(First.Value, null)).Should().Be((fingerprint, channel), "agents enrolled before keep working");

        File.ReadAllText(CaKey).Should().NotContain("-----BEGIN PRIVATE KEY-----");
        File.ReadAllText(ChannelKey).Should().NotContain("-----BEGIN PRIVATE KEY-----");
        using var ca = X509CertificateLoader.LoadCertificateFromFile(Path.Combine(_data, "ca", InternalCertificateAuthority.CertificateFileName));
        AgentChannelTrust.ChainsTo(issuedBefore, ca).Should().BeTrue();
        using var issuedAfter = IssueAgentCertificate(new KeyWrapCertificates(First.Value, null));
        AgentChannelTrust.ChainsTo(issuedAfter, ca).Should().BeTrue();
        issuedBefore.Dispose();
    }

    [Fact]
    public void Rotation_ReencryptsWithTheCurrentCertificate_ThenThePreviousOneCanBeRemoved()
    {
        var before = Start(new KeyWrapCertificates(First.Value, null));
        var encryptedWithFirst = File.ReadAllText(CaKey);

        Start(new KeyWrapCertificates(Second.Value, First.Value)).Should().Be(before);
        File.ReadAllText(CaKey).Should().NotBe(encryptedWithFirst);

        Start(new KeyWrapCertificates(Second.Value, null)).Should().Be(before);
        var withFirstOnly = () => Start(new KeyWrapCertificates(First.Value, null));
        withFirstOnly.Should().Throw<InvalidOperationException>().WithMessage("*PreviousCertificatePath*");
    }

    [Fact]
    public void EncryptedKey_WithoutCertificate_IsRefused_AndLeftUnchanged()
    {
        Start(new KeyWrapCertificates(First.Value, null));
        var content = File.ReadAllText(CaKey);

        var act = () => Start(null);

        act.Should().Throw<InvalidOperationException>().WithMessage("*no key ring certificate*CertificatePath*");
        File.ReadAllText(CaKey).Should().Be(content);
        File.Exists(Path.Combine(_data, "ca", InternalCertificateAuthority.CertificateFileName)).Should().BeTrue();
    }

    [Fact]
    public void EncryptedKey_FromAnUnconfiguredCertificate_IsRefused_AndLeftUnchanged()
    {
        Start(new KeyWrapCertificates(First.Value, null));
        var content = File.ReadAllText(CaKey);

        var act = () => Start(new KeyWrapCertificates(Second.Value, null));

        act.Should().Throw<InvalidOperationException>().WithMessage("*not configured*PreviousCertificatePath*");
        File.ReadAllText(CaKey).Should().Be(content);
    }

    [Theory]
    [InlineData("missing-wrap")]
    [InlineData("damaged-wrap")]
    [InlineData("damaged-key")]
    public void DamagedEncryptedKey_IsRefused_AndNeverReplaced(string damage)
    {
        Start(new KeyWrapCertificates(First.Value, null));
        var content = File.ReadAllText(CaKey);
        var damaged = damage switch
        {
            "missing-wrap" => content[..content.IndexOf("-----BEGIN WRAPPED", StringComparison.Ordinal)],
            "damaged-wrap" => ReplaceBlock(content, ProtectedKeyFile.WrapLabel, [9, 9, 9]),
            _ => ReplaceBlock(content, ProtectedKeyFile.EncryptedKeyLabel, RandomNumberGenerator.GetBytes(200)),
        };
        File.WriteAllText(CaKey, damaged);

        var act = () => Start(new KeyWrapCertificates(First.Value, null));

        act.Should().Throw<InvalidOperationException>().WithMessage("*ca.key*");
        File.ReadAllText(CaKey).Should().Be(damaged);
    }

    [Fact]
    public void WrappedPassword_OpensTheKeyAsStandardPkcs8()
    {
        // The recovery procedure of docs/DEPLOYMENT.md: RSA-OAEP-SHA256 then an ordinary encrypted PKCS#8.
        Start(new KeyWrapCertificates(First.Value, null));
        var content = File.ReadAllText(CaKey);
        var wrap = Block(content, ProtectedKeyFile.WrapLabel);
        wrap[0].Should().Be(1);
        wrap[1..33].Should().Equal(First.Value.GetCertHash(HashAlgorithmName.SHA256));

        using var rsa = First.Value.GetRSAPrivateKey()!;
        var password = rsa.Decrypt(wrap[33..], RSAEncryptionPadding.OaepSHA256);
        using var key = ECDsa.Create();
        key.ImportFromEncryptedPem(content, password);
        using var ca = X509CertificateLoader.LoadCertificateFromFile(Path.Combine(_data, "ca", InternalCertificateAuthority.CertificateFileName));
        key.ExportSubjectPublicKeyInfo().Should().Equal(ca.GetECDsaPublicKey()!.ExportSubjectPublicKeyInfo());
    }

    public void Dispose() => Directory.Delete(_data, recursive: true);

    private CertificateAuthoritySettings Settings(KeyWrapCertificates? protection) =>
        new(Path.Combine(_data, "ca"), Path.Combine(_data, "agents-tls"), ["127.0.0.1"], protection);

    /// <summary>Loads the CA and the channel certificate as the server does at startup.</summary>
    private (string CaFingerprint, string ChannelThumbprint) Start(KeyWrapCertificates? protection)
    {
        var settings = Settings(protection);
        using var authority = Authority(settings);
        var channel = new AgentChannelCertificateProvider(settings, authority, TimeProvider.System, NullLogger<AgentChannelCertificateProvider>.Instance);
        using var certificate = channel.GetCertificate();
        certificate.HasPrivateKey.Should().BeTrue();
        return (authority.Fingerprint, certificate.Thumbprint);
    }

    private X509Certificate2 IssueAgentCertificate(KeyWrapCertificates? protection)
    {
        using var authority = Authority(Settings(protection));
        using var agentKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var csr = new CertificateRequest("CN=agent", agentKey, HashAlgorithmName.SHA256).CreateSigningRequest();
        return X509CertificateLoader.LoadCertificate(authority.IssueAgentCertificate(csr, Guid.NewGuid()).Der);
    }

    private static InternalCertificateAuthority Authority(CertificateAuthoritySettings settings) =>
        new(settings, Options.Create(new AgentsOptions()), TimeProvider.System, NullLogger<InternalCertificateAuthority>.Instance);

    private static X509Certificate2 LoadPfx(string path)
    {
        var flags = OperatingSystem.IsWindows() ? X509KeyStorageFlags.DefaultKeySet : X509KeyStorageFlags.EphemeralKeySet;
        return X509CertificateLoader.LoadPkcs12FromFile(path, TestCertificates.DataProtectionPassword, flags);
    }

    private static byte[] Block(string content, string label)
    {
        var start = content.IndexOf($"-----BEGIN {label}-----", StringComparison.Ordinal);
        PemEncoding.TryFind(content.AsSpan(start), out var fields).Should().BeTrue();
        return Convert.FromBase64String(content.AsSpan(start)[fields.Base64Data].ToString());
    }

    private static string ReplaceBlock(string content, string label, byte[] data)
    {
        var start = content.IndexOf($"-----BEGIN {label}-----", StringComparison.Ordinal);
        PemEncoding.TryFind(content.AsSpan(start), out var fields).Should().BeTrue();
        var end = start + fields.Location.End.Value;
        return content[..start] + new string(PemEncoding.Write(label, data)) + content[end..];
    }
}
