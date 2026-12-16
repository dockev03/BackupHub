using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Xml.Linq;
using BackupHub.Server.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;

namespace BackupHub.Server.IntegrationTests;

/// <summary>The Data Protection key ring is encrypted at rest with the operator's certificate (SECURITY.md S5).</summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class DataProtectionKeyRingTests(PostgresFixture postgres)
{
    private const string Purpose = "BackupHub.Tests.KeyRing";
    private const string Secret = "restic-password-of-a-tenant";
    private static readonly XNamespace XmlDsig = "http://www.w3.org/2000/09/xmldsig#";

    [Fact]
    public async Task NewKeys_AreWrittenEncryptedWithTheCertificate()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);

        Protect(factory);

        var keys = KeyFiles(factory);
        keys.Should().NotBeEmpty();
        keys.Should().AllSatisfy(key =>
        {
            key.Should().Contain("<encryptedSecret");
            key.Should().NotContain("requiresEncryption", "no master key may be written in clear");
        });
        EncryptingCertificates(factory).Should().OnlyContain(hash => hash == Hash(TestCertificates.SharedDataProtectionPfx));
        factory.Logs.AllMessages.Should().NotContain(message => message.Contains("No XML encryptor configured", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NoCertificate_PreventsStartup()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres, WithoutCertificate());

        StartupValidationTests.ShouldRefuseToStart(factory, "CertificatePath");
    }

    public static TheoryData<string, string> UnusableCertificates => new()
    {
        { "missing", "CertificatePath" },
        { "wrong-password", "CertificatePath" },
        { "no-private-key", "CertificatePath" },
        { "small-key", "CertificatePath" },
        { "unreadable-password-file", "CertificatePasswordFile" },
        { "both-passwords", "CertificatePasswordFile" },
        { "previous-without-current", "PreviousCertificatePath" },
    };

    [Theory]
    [MemberData(nameof(UnusableCertificates))]
    public async Task UnusableCertificate_PreventsStartup(string problem, string setting)
    {
        var settings = problem switch
        {
            "missing" => Certificate(Path.Combine(Path.GetTempPath(), $"absent-{Guid.NewGuid():N}.pfx")),
            "wrong-password" => Certificate(TestCertificates.SharedDataProtectionPfx, "not-the-password"),
            "no-private-key" => Certificate(TestCertificates.WriteDataProtectionPfx("public-only", withPrivateKey: false)),
            "small-key" => Certificate(TestCertificates.WriteDataProtectionPfx("small", keySize: 1024)),
            "unreadable-password-file" => PasswordFile(Path.Combine(Path.GetTempPath(), $"absent-{Guid.NewGuid():N}.txt")),
            "both-passwords" => PasswordFile(WritePasswordFile(TestCertificates.DataProtectionPassword), keepPassword: true),
            _ => With(WithoutCertificate(), ("BackupHub:DataProtection:PreviousCertificatePath", TestCertificates.SharedDataProtectionPfx)),
        };
        await using var factory = await ServerFactory.CreateAsync(postgres, settings);

        StartupValidationTests.ShouldRefuseToStart(factory, setting);
    }

    [Fact]
    public async Task PasswordFile_IsReadWithoutItsFinalLineBreak()
    {
        await using var factory = await ServerFactory.CreateAsync(
            postgres,
            PasswordFile(WritePasswordFile(TestCertificates.DataProtectionPassword + "\n")));

        Protect(factory);

        KeyFiles(factory).Should().AllSatisfy(key => key.Should().Contain("<encryptedSecret"));
    }

    [Fact]
    public async Task ExplicitOptOut_KeepsTheKeysInClear_AndWarns()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres, Unprotected());

        Protect(factory);

        KeyFiles(factory).Should().AllSatisfy(key => key.Should().Contain("requiresEncryption"));
        factory.Logs.Messages.Should().Contain(message => message.Contains("stored unencrypted", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExistingUnencryptedKeyRing_IsEncryptedAtStartup_AndItsSecretsStayReadable()
    {
        string dataDirectory;
        string connectionString;
        string payload;
        await using (var before = await ServerFactory.CreateAsync(postgres, Unprotected()))
        {
            payload = Protect(before);
            KeyFiles(before).Should().AllSatisfy(key => key.Should().Contain("requiresEncryption"));
            (dataDirectory, connectionString) = (before.DataDirectory, before.ConnectionString);
        }

        await using var after = await ServerFactory.CreateAsync(postgres, dataDirectory: dataDirectory, connectionString: connectionString);

        Unprotect(after, payload).Should().Be(Secret);
        KeyFiles(after).Should().AllSatisfy(key =>
        {
            key.Should().Contain("<encryptedSecret");
            key.Should().NotContain("requiresEncryption");
        });
        if (!OperatingSystem.IsWindows())
        {
            foreach (var path in Directory.EnumerateFiles(KeysDirectory(after), "*.xml"))
            {
                File.GetUnixFileMode(path).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
    }

    [Fact]
    public async Task CertificateRotation_ReencryptsTheKeys_ThenThePreviousCertificateCanBeRemoved()
    {
        var oldCertificate = TestCertificates.WriteDataProtectionPfx("old");
        var newCertificate = TestCertificates.WriteDataProtectionPfx("new");
        string dataDirectory;
        string connectionString;
        string payload;
        await using (var first = await ServerFactory.CreateAsync(postgres, Certificate(oldCertificate)))
        {
            payload = Protect(first);
            (dataDirectory, connectionString) = (first.DataDirectory, first.ConnectionString);
        }

        var rotation = With(
            Certificate(newCertificate),
            ("BackupHub:DataProtection:PreviousCertificatePath", oldCertificate),
            ("BackupHub:DataProtection:PreviousCertificatePassword", TestCertificates.DataProtectionPassword));
        await using (var rotating = await ServerFactory.CreateAsync(postgres, rotation, dataDirectory, connectionString))
        {
            Unprotect(rotating, payload).Should().Be(Secret);
            EncryptingCertificates(rotating).Should().OnlyContain(hash => hash == Hash(newCertificate));
        }

        await using var after = await ServerFactory.CreateAsync(postgres, Certificate(newCertificate), dataDirectory, connectionString);

        Unprotect(after, payload).Should().Be(Secret);
    }

    [Fact]
    public async Task KeyFromAnUnconfiguredCertificate_IsReported_AndLeftAsItIs()
    {
        string dataDirectory;
        string connectionString;
        await using (var first = await ServerFactory.CreateAsync(postgres, Certificate(TestCertificates.WriteDataProtectionPfx("lost"))))
        {
            Protect(first);
            (dataDirectory, connectionString) = (first.DataDirectory, first.ConnectionString);
        }

        var files = Directory.EnumerateFiles(Path.Combine(dataDirectory, "keys"), "*.xml").ToDictionary(path => path, File.ReadAllText);

        await using var second = await ServerFactory.CreateAsync(postgres, dataDirectory: dataDirectory, connectionString: connectionString);
        _ = second.Services;

        second.Logs.Messages.Should().Contain(message => message.Contains("not configured", StringComparison.Ordinal));
        foreach (var (path, content) in files)
        {
            File.ReadAllText(path).Should().Be(content);
        }
    }

    [Fact]
    public async Task AgentKeysInClear_AreEncryptedAtStartup_AndTheCaIsKept()
    {
        string dataDirectory;
        string connectionString;
        string caCertificate;
        await using (var before = await ServerFactory.CreateAsync(postgres, Unprotected()))
        {
            before.StartKestrel();
            AgentKeyFiles(before).Should().AllSatisfy(key => key.Should().Contain("-----BEGIN PRIVATE KEY-----"));
            caCertificate = File.ReadAllText(Path.Combine(before.DataDirectory, "ca", "ca.crt"));
            (dataDirectory, connectionString) = (before.DataDirectory, before.ConnectionString);
        }

        await using var after = await ServerFactory.CreateAsync(postgres, dataDirectory: dataDirectory, connectionString: connectionString);
        after.StartKestrel();

        AgentKeyFiles(after).Should().AllSatisfy(key =>
        {
            key.Should().Contain("-----BEGIN ENCRYPTED PRIVATE KEY-----");
            key.Should().NotContain("-----BEGIN PRIVATE KEY-----");
        });
        File.ReadAllText(Path.Combine(dataDirectory, "ca", "ca.crt")).Should().Be(caCertificate, "enrolled agents keep trusting the server");
        after.Logs.Messages.Should().Contain(message => message.Contains("Encrypted the private key ca.key", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EncryptedAgentKeys_WithoutTheCertificate_PreventStartup_AndAreNotReplaced()
    {
        string dataDirectory;
        string connectionString;
        await using (var first = await ServerFactory.CreateAsync(postgres))
        {
            first.StartKestrel();
            (dataDirectory, connectionString) = (first.DataDirectory, first.ConnectionString);
        }

        var caKey = File.ReadAllText(Path.Combine(dataDirectory, "ca", "ca.key"));
        await using var second = await ServerFactory.CreateAsync(postgres, Unprotected(), dataDirectory, connectionString);

        var start = second.StartKestrel;

        var thrown = start.Should().Throw<Exception>().Which;
        (thrown.ToString() + string.Join('\n', second.Logs.AllMessages)).Should().Contain("no key ring certificate is configured");
        File.ReadAllText(Path.Combine(dataDirectory, "ca", "ca.key")).Should().Be(caKey);
    }

    private static List<string> AgentKeyFiles(ServerFactory factory) =>
    [
        File.ReadAllText(Path.Combine(factory.DataDirectory, "ca", "ca.key")),
        File.ReadAllText(Path.Combine(factory.DataDirectory, "agents-tls", "server.key")),
    ];

    private static string Protect(ServerFactory factory) =>
        factory.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector(Purpose).Protect(Secret);

    private static string Unprotect(ServerFactory factory, string payload) =>
        factory.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector(Purpose).Unprotect(payload);

    private static string KeysDirectory(ServerFactory factory) => Path.Combine(factory.DataDirectory, "keys");

    private static List<string> KeyFiles(ServerFactory factory) =>
        [.. Directory.EnumerateFiles(KeysDirectory(factory), "key-*.xml").Select(File.ReadAllText)];

    /// <summary>SHA-256 of the certificates named by the encrypted keys.</summary>
    private static List<string> EncryptingCertificates(ServerFactory factory) =>
    [
        .. Directory.EnumerateFiles(KeysDirectory(factory), "key-*.xml")
            .SelectMany(path => XDocument.Load(path).Descendants(XmlDsig + "X509Certificate"))
            .Select(element =>
            {
                using var certificate = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(element.Value));
                return certificate.GetCertHashString(HashAlgorithmName.SHA256);
            }),
    ];

    private static string Hash(string pfx)
    {
        using var certificate = X509CertificateLoader.LoadPkcs12FromFile(pfx, TestCertificates.DataProtectionPassword);
        return certificate.GetCertHashString(HashAlgorithmName.SHA256);
    }

    private static string WritePasswordFile(string content)
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory("bh-dp-password-").FullName, "password");
        File.WriteAllText(path, content);
        return path;
    }

    private static Dictionary<string, string?> Certificate(string path, string password = TestCertificates.DataProtectionPassword) => new()
    {
        ["BackupHub:DataProtection:CertificatePath"] = path,
        ["BackupHub:DataProtection:CertificatePassword"] = password,
    };

    private static Dictionary<string, string?> PasswordFile(string passwordFile, bool keepPassword = false) => new()
    {
        ["BackupHub:DataProtection:CertificatePath"] = TestCertificates.SharedDataProtectionPfx,
        ["BackupHub:DataProtection:CertificatePassword"] = keepPassword ? TestCertificates.DataProtectionPassword : string.Empty,
        ["BackupHub:DataProtection:CertificatePasswordFile"] = passwordFile,
    };

    private static Dictionary<string, string?> WithoutCertificate() => new()
    {
        ["BackupHub:DataProtection:CertificatePath"] = string.Empty,
        ["BackupHub:DataProtection:CertificatePassword"] = string.Empty,
    };

    private static Dictionary<string, string?> Unprotected() =>
        With(WithoutCertificate(), ("BackupHub:DataProtection:AllowUnprotectedKeys", "true"));

    private static Dictionary<string, string?> With(Dictionary<string, string?> settings, params (string Key, string Value)[] extra)
    {
        foreach (var (key, value) in extra)
        {
            settings[key] = value;
        }

        return settings;
    }
}
