using System.Security.Cryptography;
using BackupHub.Agent.Updates;

namespace BackupHub.Agent.Tests.Distribution;

/// <summary>
/// 10d-1: the release scripts. <c>sign-package.sh</c> is run with the real <c>minisign</c> and its signature checked by
/// the agent's verifier (skipped where minisign is not installed); <c>release-notes.sh</c> on a throwaway repository.
/// </summary>
[Collection("Distribution")]
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class ReleaseScriptTests : IDisposable
{
    private readonly string _directory;

    public ReleaseScriptTests()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The release scripts run on Linux.");
        _directory = DistributionTools.NewTempDirectory();
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static string SignScript => Path.Combine(DistributionTools.RepoRoot, "deploy", "agent", "sign-package.sh");

    private static string NotesScript => Path.Combine(DistributionTools.RepoRoot, "deploy", "release", "release-notes.sh");

    private static bool HasMinisign() =>
        Environment.GetEnvironmentVariable("PATH")?.Split(Path.PathSeparator)
            .Any(dir => dir.Length > 0 && File.Exists(Path.Combine(dir, "minisign"))) ?? false;

    /// <summary>A key pair made by minisign itself, without a password (-W), in the test folder.</summary>
    private (string PublicKey, string SecretKeyFile) GenerateKey()
    {
        var pub = Path.Combine(_directory, "brand.pub");
        var key = Path.Combine(_directory, "brand.key");
        var result = DistributionTools.Run("minisign", ["-G", "-W", "-f", "-p", pub, "-s", key]);
        result.ExitCode.Should().Be(0, result.All);
        return (File.ReadAllLines(pub)[1].Trim(), key);
    }

    private string WritePackage(int size = 200_000)
    {
        var path = Path.Combine(_directory, "backuphub-agent-1.3.0-linux-x64");
        File.WriteAllBytes(path, RandomNumberGenerator.GetBytes(size));
        return path;
    }

    private static Task<UpdateVerification> VerifyAsync(string publicKey, string package, string? signature = null) =>
        new UpdatePackageVerifier(UpdateTrustAnchor.Parse(publicKey)).VerifyAsync(
            File.OpenRead(package),
            signature ?? File.ReadAllText(package + ".minisig"),
            Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(package))),
            new UpdateExpectation("backuphub-agent", "linux-x64", "1.2.0", AllowDowngrade: false),
            TestContext.Current.CancellationToken);

    [Fact]
    public async Task APackageSignedByTheRealMinisign_IsAcceptedByTheAgent()
    {
        Assert.SkipUnless(HasMinisign(), "minisign is not installed.");
        var (publicKey, secretKey) = GenerateKey();
        var package = WritePackage();

        var result = DistributionTools.Run("bash", [SignScript, package, "linux-x64", "1.3.0", "--key", secretKey]);

        result.ExitCode.Should().Be(0, result.All);
        result.Output.Should().Contain(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(package))))
            .And.Contain("product=backuphub-agent version=1.3.0 rid=linux-x64");
        var verification = await VerifyAsync(publicKey, package);
        verification.Accepted.Should().BeTrue(verification.ReasonCode);
        verification.Version.Should().Be("1.3.0");
    }

    [Fact]
    public async Task APackageChangedAfterSigning_OrSignedForAnotherPlatform_IsRefused()
    {
        Assert.SkipUnless(HasMinisign(), "minisign is not installed.");
        var (publicKey, secretKey) = GenerateKey();
        var package = WritePackage();
        DistributionTools.Run("bash", [SignScript, package, "linux-x64", "1.3.0", "--key", secretKey]).ExitCode.Should().Be(0);
        var signature = File.ReadAllText(package + ".minisig");

        File.AppendAllText(package, "x");
        (await VerifyAsync(publicKey, package, signature)).Accepted.Should().BeFalse();

        var arm = DistributionTools.Run("bash", [SignScript, package, "linux-arm64", "1.3.0", "--key", secretKey]);
        arm.ExitCode.Should().Be(0, arm.All);
        var verification = await VerifyAsync(publicKey, package);
        verification.Accepted.Should().BeFalse();
        verification.ReasonCode.Should().Be("wrong_platform");
    }

    [Fact]
    public void SignPackage_RefusesAPreReleaseVersion()
    {
        var package = WritePackage(10);
        var key = DistributionTools.WriteFile(_directory, "brand.key", "not used");

        var result = DistributionTools.Run("bash", [SignScript, package, "linux-x64", "1.3.0-rc.1", "--key", key]);

        result.ExitCode.Should().Be(2);
        result.Error.Should().Contain("without a leading zero or a suffix");
        File.Exists(package + ".minisig").Should().BeFalse();
    }

    private ProcessResult Git(params string[] arguments) =>
        DistributionTools.Run("git", ["-C", _directory, "-c", "user.name=t", "-c", "user.email=t@example.invalid", .. arguments]);

    private void Commit(string message)
    {
        Git("commit", "--allow-empty", "--quiet", "-m", message).ExitCode.Should().Be(0);
    }

    private ProcessResult Notes(params string[] arguments) =>
        DistributionTools.Run("bash", [NotesScript, .. arguments], environment: new Dictionary<string, string?>
        {
            ["GIT_DIR"] = Path.Combine(_directory, ".git"),
            ["GIT_WORK_TREE"] = _directory,
        });

    private void Repository()
    {
        Git("init", "--quiet").ExitCode.Should().Be(0);
        Commit("feat: before the previous release");
        Git("tag", "-a", "v1.0.0", "-m", "v1.0.0").ExitCode.Should().Be(0);
        Commit("feat: something done in the candidate");
        Git("tag", "-a", "v1.1.0-rc.1", "-m", "rc").ExitCode.Should().Be(0);
        Commit("feat(agent): a new verb (#12)");
        Commit("fix: a crash");
        Commit("security: a hardening");
        Commit("refactor!: an API renamed");
        Commit("docs: the guide\n\nBREAKING CHANGE: nothing really");
        Commit("an old-style subject");
        Git("tag", "-a", "v1.1.0", "-m", "v1.1.0").ExitCode.Should().Be(0);
    }

    [Fact]
    public void ReleaseNotes_GroupTheCommitsSinceThePreviousRelease_SkippingPreReleases()
    {
        Repository();

        var result = Notes("v1.1.0", "--repo-url", "https://example.invalid/r/", "--image", "ghcr.io/o/r/server:1.1.0");

        result.ExitCode.Should().Be(0, result.All);
        var notes = result.Output;
        notes.Should().StartWith("## v1.1.0\n\nChangements depuis v1.0.0.");
        notes.Should().Contain("### Nouveautés\n\n- a new verb ([#12](https://example.invalid/r/pull/12))\n- something done in the candidate\n");
        notes.Should().Contain("### Corrections\n\n- a crash\n");
        notes.Should().Contain("### Sécurité\n\n- a hardening\n");
        notes.Should().Contain("### Ruptures\n\n- the guide\n- an API renamed\n");
        notes.Should().Contain("### Maintenance\n\n- an old-style subject\n- an API renamed\n");
        notes.Should().Contain("`ghcr.io/o/r/server:1.1.0`").And.Contain("BACKUPHUB_VERSION=1.1.0");
        notes.Should().NotContain("before the previous release").And.NotContain("Préversion").And.NotContain("Authenticode");
    }

    [Fact]
    public void ReleaseNotes_OfAPreRelease_OrTheFirstRelease_SayIt()
    {
        Repository();

        var candidate = Notes("v1.1.0-rc.1", "--unsigned-msi");
        candidate.ExitCode.Should().Be(0, candidate.All);
        candidate.Output.Should().Contain("Préversion").And.Contain("Changements depuis v1.0.0.")
            .And.Contain("- something done in the candidate").And.Contain("Authenticode");

        var first = Notes("v1.0.0");
        first.ExitCode.Should().Be(0, first.All);
        first.Output.Should().Contain("Première version publiée.").And.Contain("- before the previous release");
    }

    [Theory]
    [InlineData("1.1.0")]
    [InlineData("v1.1")]
    [InlineData("v01.1.0")]
    [InlineData("v9.9.9")]
    public void ReleaseNotes_RefuseAnInvalidOrUnknownTag(string tag)
    {
        Repository();

        var result = Notes(tag);

        result.ExitCode.Should().Be(2);
        result.Output.Should().BeEmpty();
    }
}
