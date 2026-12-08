using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BackupHub.Application.Agents;
using BackupHub.Contracts;
using BackupHub.Infrastructure.Agents;
using BackupHub.Infrastructure.Pki;
using BackupHub.Server.IntegrationTests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BackupHub.Server.IntegrationTests;

/// <summary>SECURITY.md S3: the internal CA, the agent certificates it signs and the agents channel certificate.</summary>
public sealed class CertificateAuthorityTests : IDisposable
{
    private readonly string _data = Directory.CreateTempSubdirectory("bh-ca-").FullName;

    private CertificateAuthoritySettings Settings(params string[] names) =>
        new(Path.Combine(_data, "ca"), Path.Combine(_data, "agents-tls"), names.Length == 0 ? ["127.0.0.1", "agents.example.test"] : names);

    private static InternalCertificateAuthority Authority(CertificateAuthoritySettings settings, TimeSpan? lifetime = null) =>
        new(settings, Options.Create(new AgentsOptions { CertificateLifetime = lifetime ?? TimeSpan.FromDays(90) }), TimeProvider.System, NullLogger<InternalCertificateAuthority>.Instance);

    private static AgentChannelCertificateProvider Channel(CertificateAuthoritySettings settings, InternalCertificateAuthority authority) =>
        new(settings, authority, TimeProvider.System, NullLogger<AgentChannelCertificateProvider>.Instance);

    [Fact]
    public void Ca_IsGeneratedOnceAndReloadedWithTheSameFingerprint()
    {
        var settings = Settings();
        string fingerprint;
        using (var first = Authority(settings))
        {
            fingerprint = first.Fingerprint;
            first.Certificate.Extensions.OfType<X509BasicConstraintsExtension>().Single().CertificateAuthority.Should().BeTrue();
            first.Certificate.GetECDsaPublicKey()!.KeySize.Should().Be(256);
            first.Certificate.NotAfter.Should().BeAfter(DateTime.UtcNow.AddYears(9));
        }

        using var second = Authority(settings);
        second.Fingerprint.Should().Be(fingerprint);
        fingerprint.Should().MatchRegex("^([0-9A-F]{2}:){31}[0-9A-F]{2}$");
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public void Ca_KeyFilesAreOwnerOnly()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes.");
        var settings = Settings();
        using var authority = Authority(settings);
        _ = authority.Fingerprint;

        File.GetUnixFileMode(settings.CaDirectory).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.GetUnixFileMode(Path.Combine(settings.CaDirectory, InternalCertificateAuthority.KeyFileName)).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    [Fact]
    public void Ca_HalfPresent_IsNotReplaced()
    {
        var settings = Settings();
        using (var authority = Authority(settings))
        {
            _ = authority.Fingerprint;
        }

        File.Delete(Path.Combine(settings.CaDirectory, InternalCertificateAuthority.KeyFileName));
        using var broken = Authority(settings);

        var act = () => broken.Fingerprint;

        act.Should().Throw<InvalidOperationException>().WithMessage("*incomplete*");
        File.Exists(Path.Combine(settings.CaDirectory, InternalCertificateAuthority.KeyFileName)).Should().BeFalse();
    }

    [Fact]
    public void AgentCertificate_NamesTheAgentAndIsForClientAuthenticationOnly()
    {
        using var authority = Authority(Settings());
        var agentId = Guid.NewGuid();

        var issued = authority.IssueAgentCertificate(TestCsr.Ecdsa(subject: "CN=other-agent, O=Evil"), agentId);

        using var certificate = X509CertificateLoader.LoadCertificate(issued.Der);
        certificate.Subject.Should().Be($"CN={agentId:D}");
        certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>().Single().EnhancedKeyUsages.Cast<Oid>()
            .Select(o => o.Value).Should().Equal("1.3.6.1.5.5.7.3.2");
        certificate.Extensions.OfType<X509BasicConstraintsExtension>().Single().CertificateAuthority.Should().BeFalse();
        issued.Thumbprint.Should().Be(certificate.GetCertHashString(HashAlgorithmName.SHA256));
        issued.SerialNumber.Should().Be(certificate.SerialNumber);
        (issued.NotAfter - DateTimeOffset.UtcNow).Should().BeCloseTo(TimeSpan.FromDays(90), TimeSpan.FromMinutes(1));

        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(authority.Certificate);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.Build(certificate).Should().BeTrue();
    }

    [Fact]
    public void AgentCertificate_LifetimeFollowsTheOptions()
    {
        using var authority = Authority(Settings(), TimeSpan.FromMinutes(30));

        var issued = authority.IssueAgentCertificate(TestCsr.Ecdsa(), Guid.NewGuid());

        (issued.NotAfter - DateTimeOffset.UtcNow).Should().BeCloseTo(TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(1));
    }

    [Fact]
    public void AgentCertificate_AcceptsP384AndRsa3072()
    {
        using var authority = Authority(Settings());

        authority.IssueAgentCertificate(TestCsr.Ecdsa(ECCurve.NamedCurves.nistP384), Guid.NewGuid()).Der.Should().NotBeEmpty();
        authority.IssueAgentCertificate(TestCsr.Rsa(3072), Guid.NewGuid()).Der.Should().NotBeEmpty();
    }

    public static TheoryData<string> RefusedRequests => ["rsa2048", "p521", "tampered", "garbage", "empty", "trailing", "huge"];

    [Theory]
    [MemberData(nameof(RefusedRequests))]
    public void AgentCertificate_RefusesBadRequests(string kind)
    {
        using var authority = Authority(Settings());
        var csr = kind switch
        {
            "rsa2048" => TestCsr.Rsa(2048),
            "p521" => TestCsr.Ecdsa(ECCurve.NamedCurves.nistP521),
            "tampered" => TestCsr.Tampered(),
            "garbage" => RandomNumberGenerator.GetBytes(300),
            "empty" => [],
            "trailing" => [.. TestCsr.Ecdsa(), 0x00],
            _ => new byte[InternalCertificateAuthority.MaxCsrLength + 1],
        };

        var act = () => authority.IssueAgentCertificate(csr, Guid.NewGuid());

        act.Should().Throw<InvalidCertificateRequestException>();
    }

    [Fact]
    public void ChannelCertificate_CarriesTheConfiguredNamesAndChainsToTheCa()
    {
        var settings = Settings("192.168.1.20", "backup.lan");
        using var authority = Authority(settings);

        using var certificate = Channel(settings, authority).GetCertificate();

        certificate.HasPrivateKey.Should().BeTrue();
        var san = certificate.Extensions.OfType<X509SubjectAlternativeNameExtension>().Single();
        san.EnumerateIPAddresses().Select(ip => ip.ToString()).Should().Equal("192.168.1.20");
        san.EnumerateDnsNames().Should().Equal("backup.lan");
        certificate.Issuer.Should().Be(authority.Certificate.Subject);
        certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>().Single().EnhancedKeyUsages.Cast<Oid>()
            .Select(o => o.Value).Should().Equal("1.3.6.1.5.5.7.3.1");
    }

    [Fact]
    public void ChannelCertificate_IsKeptAcrossRestartsAndReissuedWhenTheNamesChange()
    {
        var settings = Settings("10.0.0.5");
        string thumbprint;
        using (var authority = Authority(settings))
        using (var first = Channel(settings, authority).GetCertificate())
        {
            thumbprint = first.Thumbprint;
        }

        using (var authority = Authority(settings))
        using (var again = Channel(settings, authority).GetCertificate())
        {
            again.Thumbprint.Should().Be(thumbprint);
        }

        var renamed = Settings("10.0.0.6");
        using var renamedAuthority = Authority(renamed);
        using var reissued = Channel(renamed, renamedAuthority).GetCertificate();
        reissued.Thumbprint.Should().NotBe(thumbprint);
    }

    [Fact]
    public void ChannelCertificate_IsReissuedWhenTheCaChanges()
    {
        var settings = Settings();
        string thumbprint;
        using (var authority = Authority(settings))
        using (var first = Channel(settings, authority).GetCertificate())
        {
            thumbprint = first.Thumbprint;
        }

        Directory.Delete(settings.CaDirectory, recursive: true);
        using var newAuthority = Authority(settings);
        using var reissued = Channel(settings, newAuthority).GetCertificate();

        reissued.Thumbprint.Should().NotBe(thumbprint);
        reissued.Issuer.Should().Be(newAuthority.Certificate.Subject);
    }

    [Fact]
    public void ChannelCertificate_LetsTheAgentPinTheCaByItsFingerprint()
    {
        var settings = Settings();
        using var authority = Authority(settings);
        using var certificate = Channel(settings, authority).GetCertificate();

        using var pinned = AgentChannelTrust.FindPinnedCa(certificate, AgentChannelTrust.ParseFingerprint(authority.Fingerprint));

        pinned.Should().NotBeNull();
        pinned!.RawData.Should().Equal(authority.CertificateDer);
        AgentChannelTrust.FindPinnedCa(certificate, SHA256.HashData("another CA"u8)).Should().BeNull();
    }

    [Fact]
    public void ChannelCertificate_EmbeddingTheRealCaWithoutItsSignature_IsNotTrusted()
    {
        using var authority = Authority(Settings());
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509Extension(new Oid(AgentChannelTrust.CaCertificateExtensionOid), authority.CertificateDer, false));
        using var forged = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));

        AgentChannelTrust.FindPinnedCa(forged, AgentChannelTrust.ParseFingerprint(authority.Fingerprint)).Should().BeNull();
    }

    [Fact]
    public void ExtensionOid_ArcsFitIn32Bits()
    {
        // Windows CryptoAPI fails on larger arcs (a 2.25 UUID arc made every extension of the certificate unreadable).
        var arcs = AgentChannelTrust.CaCertificateExtensionOid.Split('.');
        arcs.Where(arc => !uint.TryParse(arc, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var _))
            .Should().BeEmpty();
    }

    [Theory]
    [InlineData("")]
    [InlineData("AB:CD")]
    [InlineData("zz00000000000000000000000000000000000000000000000000000000000000")]
    public void Fingerprint_MalformedValuesAreRefused(string value)
    {
        var act = () => AgentChannelTrust.ParseFingerprint(value);

        act.Should().Throw<FormatException>();
    }

    public void Dispose() => Directory.Delete(_data, recursive: true);
}
