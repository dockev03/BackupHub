using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using BackupHub.Agent.Identity;

namespace BackupHub.Agent.Tests;

/// <summary>The agent's private key is stored protected (0600 on Linux, DPAPI machine on Windows).</summary>
public sealed class AgentIdentityStoreTests : IDisposable
{
    private readonly string _dataDirectory = Directory.CreateTempSubdirectory("bh-agent-data-").FullName;
    private readonly TestPki _pki = new();

    public void Dispose() => _pki.Dispose();

    private string IdentityFile(string name) => Path.Combine(_dataDirectory, AgentIdentityStore.DirectoryName, name);

    private Guid SaveIdentity(AgentIdentityStore store)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var agentId = Guid.NewGuid();
        store.Save(key, _pki.Issue(key, agentId), _pki.Ca.RawData);
        return agentId;
    }

    [Fact]
    public void NotEnrolled_LoadsNothing()
    {
        var store = new AgentIdentityStore(_dataDirectory);

        store.IsEnrolled.Should().BeFalse();
        store.Load().Should().BeNull();
    }

    [Fact]
    public void SavedIdentity_IsLoadedWithAUsableKey()
    {
        var store = new AgentIdentityStore(_dataDirectory);
        var agentId = SaveIdentity(store);

        using var identity = new AgentIdentityStore(_dataDirectory).Load();

        identity.Should().NotBeNull();
        identity!.AgentId.Should().Be(agentId);
        identity.Ca.RawData.Should().Equal(_pki.Ca.RawData);
        identity.Certificate.HasPrivateKey.Should().BeTrue();
        using var key = identity.Certificate.GetECDsaPrivateKey()!;
        var signature = key.SignData("proof"u8, HashAlgorithmName.SHA256);
        using var publicKey = identity.Certificate.GetECDsaPublicKey()!;
        publicKey.VerifyData("proof"u8, signature, HashAlgorithmName.SHA256).Should().BeTrue();
        Directory.GetFiles(Path.Combine(_dataDirectory, AgentIdentityStore.DirectoryName), "*.tmp").Should().BeEmpty();
    }

    [Fact]
    public void IncompleteIdentity_IsRefused()
    {
        var store = new AgentIdentityStore(_dataDirectory);
        SaveIdentity(store);
        File.Delete(IdentityFile(AgentIdentityStore.KeyFileName));

        var load = () => store.Load();

        load.Should().Throw<InvalidOperationException>().WithMessage("*incomplete*");
    }

    [Fact]
    public void CertificateOfAnotherKey_IsRefused()
    {
        var store = new AgentIdentityStore(_dataDirectory);
        SaveIdentity(store);
        using var otherKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        File.WriteAllText(IdentityFile(AgentIdentityStore.CertificateFileName), PemEncoding.WriteString("CERTIFICATE", _pki.Issue(otherKey, Guid.NewGuid())));

        var load = () => store.Load();

        load.Should().Throw<InvalidOperationException>().WithMessage("*private key*");
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public void Unix_KeyIsReadableByOwnerOnly()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes do not exist on Windows.");
        SaveIdentity(new AgentIdentityStore(_dataDirectory));

        File.GetUnixFileMode(IdentityFile(AgentIdentityStore.KeyFileName)).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.GetUnixFileMode(Path.Combine(_dataDirectory, AgentIdentityStore.DirectoryName))
            .Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void Windows_KeyIsEncryptedWithDpapiAndTheFolderIsRestricted()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "DPAPI and ACLs exist on Windows only.");
        SaveIdentity(new AgentIdentityStore(_dataDirectory));

        var stored = File.ReadAllBytes(IdentityFile(AgentIdentityStore.KeyFileName));
        Encoding.ASCII.GetString(stored).Should().NotContain("PRIVATE KEY");
        var unprotect = () => ProtectedData.Unprotect(stored, null, DataProtectionScope.LocalMachine);
        unprotect.Should().Throw<CryptographicException>("the blob is bound to the agent's entropy");

        var security = new DirectoryInfo(Path.Combine(_dataDirectory, AgentIdentityStore.DirectoryName)).GetAccessControl();
        security.AreAccessRulesProtected.Should().BeTrue("the folder does not inherit the permissions of its parent");
        var sids = security.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier))
            .Cast<System.Security.AccessControl.FileSystemAccessRule>()
            .Select(r => r.IdentityReference.Value);
        sids.Should().NotContain("S-1-1-0", "Everyone has no access").And.NotContain("S-1-5-32-545", "Users have no access");
    }
}
