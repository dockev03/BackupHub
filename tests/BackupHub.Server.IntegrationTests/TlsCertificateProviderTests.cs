using System.Runtime.Versioning;
using System.Security.Cryptography.X509Certificates;
using BackupHub.Infrastructure.Tls;
using BackupHub.Server.IntegrationTests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace BackupHub.Server.IntegrationTests;

/// <summary>SECURITY.md S18 and ADR-0012: generated, persisted and provided UI certificates. No Docker needed.</summary>
public sealed class TlsCertificateProviderTests
{
    private readonly string _dataDirectory = Path.Combine(Directory.CreateTempSubdirectory("bh-tls-").FullName, "tls");

    private TlsCertificateProvider Provider(IReadOnlyCollection<string> names, TimeProvider? time = null, string? certPath = null, string? keyPath = null) =>
        new(new TlsCertificateSettings(certPath, keyPath, _dataDirectory, names), time ?? TimeProvider.System, NullLogger<TlsCertificateProvider>.Instance);

    [Fact]
    public void Generated_CoversTheConfiguredIpAddressesAndNames()
    {
        using var certificate = Provider(["192.168.1.10", "nas.home.arpa"]).GetCertificate();

        var san = certificate.Extensions.OfType<X509SubjectAlternativeNameExtension>().Single();
        san.EnumerateIPAddresses().Select(ip => ip.ToString()).Should().Equal("192.168.1.10");
        san.EnumerateDnsNames().Should().Equal("nas.home.arpa");
        certificate.HasPrivateKey.Should().BeTrue();
        certificate.Subject.Should().Be("CN=192.168.1.10");
    }

    [Fact]
    public void Generated_IsKeptAcrossRestarts()
    {
        using var first = Provider(["192.168.1.10"]).GetCertificate();
        using var second = Provider(["192.168.1.10"]).GetCertificate();

        second.Thumbprint.Should().Be(first.Thumbprint);
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public void Generated_PrivateKeyIsReadableByOwnerOnly()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes do not exist on Windows.");
        using var certificate = Provider(["localhost"]).GetCertificate();

        File.GetUnixFileMode(Path.Combine(_dataDirectory, TlsCertificateProvider.KeyFileName))
            .Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.GetUnixFileMode(_dataDirectory)
            .Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    [Fact]
    public void Generated_IsReplacedWhenTheNamesChange()
    {
        using var first = Provider(["192.168.1.10"]).GetCertificate();
        using var second = Provider(["192.168.1.20"]).GetCertificate();

        second.Thumbprint.Should().NotBe(first.Thumbprint);
    }

    [Fact]
    public void Generated_IsReplacedShortlyBeforeExpiry()
    {
        using var first = Provider(["localhost"]).GetCertificate();
        var nearExpiry = new FixedTimeProvider(first.NotAfter.ToUniversalTime() - TlsCertificateProvider.RenewBefore + TimeSpan.FromDays(1));

        using var second = Provider(["localhost"], nearExpiry).GetCertificate();

        second.Thumbprint.Should().NotBe(first.Thumbprint);
    }

    [Fact]
    public void Provided_IsUsedAsIs()
    {
        var (certPath, keyPath) = TestCertificates.WritePem("ui.example.test");
        var provider = Provider(["ignored"], certPath: certPath, keyPath: keyPath);

        using var certificate = provider.GetCertificate();

        provider.IsProvided.Should().BeTrue();
        certificate.Subject.Should().Be("CN=ui.example.test");
        certificate.HasPrivateKey.Should().BeTrue();
        Directory.Exists(_dataDirectory).Should().BeFalse("nothing is generated when a certificate is provided");
    }

    [Fact]
    public void Provided_MissingFile_FailsLoudly()
    {
        var provider = Provider(["ignored"], certPath: Path.Combine(_dataDirectory, "missing.crt"));

        var load = () => provider.GetCertificate();

        load.Should().Throw<FileNotFoundException>();
    }

    [Fact]
    public void TryLoadExisting_NeverGenerates()
    {
        Provider(["localhost"]).TryLoadExisting().Should().BeNull();
        Directory.Exists(_dataDirectory).Should().BeFalse();
    }

    [Fact]
    public void Fingerprint_IsFormattedLikeBrowsersShowIt()
    {
        using var certificate = Provider(["localhost"]).GetCertificate();

        TlsCertificateProvider.FormatFingerprint(certificate).Should().MatchRegex("^([0-9A-F]{2}:){31}[0-9A-F]{2}$");
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
