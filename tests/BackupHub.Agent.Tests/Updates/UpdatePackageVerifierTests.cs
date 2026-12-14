using System.Security.Cryptography;
using System.Text;
using BackupHub.Agent.Updates;

namespace BackupHub.Agent.Tests.Updates;

/// <summary>F41, S11: an update package is installed only with a valid minisign signature of a key built into the agent.</summary>
public sealed class UpdatePackageVerifierTests
{
    private const string Product = "backuphub-agent";
    private const string Platform = "linux-x64";
    private const string Comment = "product=backuphub-agent version=1.3.0 rid=linux-x64";

    private static readonly UpdateExpectation Expected = new(Product, Platform, "1.2.0", AllowDowngrade: false);

    private readonly MinisignTestKey _key = new();
    private readonly MinisignTestKey _next = new();
    private readonly byte[] _package = RandomNumberGenerator.GetBytes(300_000);

    private static UpdatePackageVerifier Verifier(params MinisignTestKey[] keys) =>
        new(UpdateTrustAnchor.Parse([.. keys.Select(k => k.PublicKey)]));

    private Task<UpdateVerification> Verify(
        string signature, UpdateExpectation? expected = null, byte[]? package = null, string? sha256 = null, UpdatePackageVerifier? verifier = null)
    {
        var bytes = package ?? _package;
        return (verifier ?? Verifier(_key)).VerifyAsync(
            new MemoryStream(bytes), signature, sha256 ?? Convert.ToHexStringLower(SHA256.HashData(bytes)), expected ?? Expected,
            TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ValidPackage_IsAccepted_WithItsVersion()
    {
        var result = await Verify(_key.Sign(_package, Comment));

        result.Accepted.Should().BeTrue(result.ReasonCode);
        result.Version.Should().Be("1.3.0");
        result.ReasonCode.Should().Be("accepted");
    }

    /// <summary>
    /// A vector made outside BouncyCastle (RFC 8032 reference Ed25519 and hashlib's BLAKE2b, seed 00..1f, key id
    /// 0102030405060708), so that the test signer and the verifier cannot share a misreading of the format.
    /// </summary>
    [Fact]
    public async Task IndependentKnownAnswerVector_IsAccepted_AndAnyChangeIsRefused()
    {
        const string publicKey = "RWQBAgMEBQYHCAOhB7/zzhC+HXDdGOdLwJln5NYwm6UNXx3chmQSVTG4";
        const string signature = """
            untrusted comment: signature from minisign secret key
            RUQBAgMEBQYHCAoP6Gzq0YOrF3PbDSv+d0iBQpnysY3bT5WCQJeFFS/QBft5EyU7+B3LSfzdg03yAOgWkldq2Cy0o8gXcMvE0gQ=
            trusted comment: product=backuphub-agent version=1.3.0 rid=linux-x64
            kDQukyP0l/j/ZA+HRDX/5FD6HUeJBRnND92Y5CVhGE03YJYTzO6SNFNinRzB6HW9L4vC+hFR4EqvtwLaT4tJCQ==
            """;
        const string sha256 = "b83731b089eee768ea24739ad90d43dea43538954e2d6c598600f88d3c5eb1a4";
        var package = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("BackupHub update package test vector\n", 100)));
        var verifier = new UpdatePackageVerifier(UpdateTrustAnchor.Parse(publicKey));

        var accepted = await Verify(signature, package: package, sha256: sha256, verifier: verifier);
        package[^1] = (byte)'!';
        var tampered = await Verify(signature, package: package, sha256: Convert.ToHexStringLower(SHA256.HashData(package)), verifier: verifier);

        accepted.Accepted.Should().BeTrue(accepted.ReasonCode);
        tampered.Rejection.Should().Be(UpdateRejection.InvalidSignature);
    }

    [Fact]
    public async Task PackageSignedWithTheNextKey_IsAccepted_DuringARotation()
    {
        var result = await Verify(_next.Sign(_package, Comment), verifier: Verifier(_key, _next));

        result.Accepted.Should().BeTrue(result.ReasonCode);
    }

    [Fact]
    public async Task TamperedPackage_IsRefused()
    {
        var signature = _key.Sign(_package, Comment);
        var tampered = (byte[])_package.Clone();
        tampered[123_456] ^= 0x01;

        // The server could send the checksum of the tampered file: the signature still refuses it.
        var result = await Verify(signature, package: tampered);

        result.Rejection.Should().Be(UpdateRejection.InvalidSignature);
    }

    [Fact]
    public async Task ChecksumThatDoesNotMatch_IsRefused()
    {
        var result = await Verify(_key.Sign(_package, Comment), sha256: new string('0', 64));

        result.Rejection.Should().Be(UpdateRejection.ChecksumMismatch);
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("ZZ00000000000000000000000000000000000000000000000000000000000000")]
    public async Task MalformedChecksum_IsRefused(string sha256)
    {
        var result = await Verify(_key.Sign(_package, Comment), sha256: sha256);

        result.Rejection.Should().Be(UpdateRejection.ChecksumMismatch);
    }

    [Fact]
    public async Task UppercaseChecksum_IsAccepted()
    {
        var result = await Verify(_key.Sign(_package, Comment), sha256: Convert.ToHexString(SHA256.HashData(_package)));

        result.Accepted.Should().BeTrue(result.ReasonCode);
    }

    [Fact]
    public async Task TamperedTrustedComment_IsRefused()
    {
        var signature = _key.Sign(_package, "product=backuphub-agent version=1.0.0 rid=linux-x64")
            .Replace("version=1.0.0", "version=9.0.0", StringComparison.Ordinal);

        var result = await Verify(signature);

        result.Rejection.Should().Be(UpdateRejection.InvalidCommentSignature);
    }

    [Fact]
    public async Task SignatureOfAnotherKey_IsRefused()
    {
        var other = new MinisignTestKey();

        var result = await Verify(other.Sign(_package, Comment));

        result.Rejection.Should().Be(UpdateRejection.UnknownKey);
    }

    [Fact]
    public async Task SignatureOfAnotherKey_ClaimingTheTrustedKeyId_IsRefused()
    {
        var other = new MinisignTestKey();

        var result = await Verify(other.Sign(_package, Comment, keyId: _key.KeyId));

        result.Rejection.Should().Be(UpdateRejection.InvalidCommentSignature);
    }

    [Fact]
    public async Task LegacySignatureOfTheWholeFile_IsRefused()
    {
        var result = await Verify(_key.Sign(_package, Comment, algorithm: "Ed"));

        result.Rejection.Should().Be(UpdateRejection.UnsupportedAlgorithm);
    }

    [Fact]
    public async Task AgentWithoutAKey_RefusesEveryPackage()
    {
        var result = await Verify(_key.Sign(_package, Comment), verifier: new UpdatePackageVerifier(UpdateTrustAnchor.Parse()));

        result.Rejection.Should().Be(UpdateRejection.NoTrustedKey);
    }

    [Theory]
    [InlineData("product=other-agent version=1.3.0 rid=linux-x64", UpdateRejection.WrongProduct)]
    [InlineData("product=backuphub-agent version=1.3.0 rid=win-x64", UpdateRejection.WrongPlatform)]
    [InlineData("product=backuphub-agent version=1.2.0 rid=linux-x64", UpdateRejection.NotNewer)]
    [InlineData("product=backuphub-agent version=1.1.9 rid=linux-x64", UpdateRejection.NotNewer)]
    [InlineData("product=backuphub-agent version=0.99.99 rid=linux-x64", UpdateRejection.NotNewer)]
    [InlineData("timestamp:1700000000\tfile:agent.tar.gz\thashed", UpdateRejection.MalformedComment)]
    [InlineData("product=backuphub-agent version=1.3.0", UpdateRejection.MalformedComment)]
    [InlineData("product=backuphub-agent version=1.3.0 rid=linux-x64 extra=1", UpdateRejection.MalformedComment)]
    [InlineData("product=backuphub-agent product=backuphub-agent version=1.3.0 rid=linux-x64", UpdateRejection.MalformedComment)]
    [InlineData("product=backuphub-agent version=1.3 rid=linux-x64", UpdateRejection.MalformedComment)]
    [InlineData("product=backuphub-agent version=01.3.0 rid=linux-x64", UpdateRejection.MalformedComment)]
    [InlineData("product=backuphub-agent version=1.3.0-beta rid=linux-x64", UpdateRejection.MalformedComment)]
    [InlineData("product=backuphub-agent  version=1.3.0 rid=linux-x64", UpdateRejection.MalformedComment)]
    public async Task SignedCommentThatDoesNotFitThisAgent_IsRefused(string comment, UpdateRejection expected)
    {
        var result = await Verify(_key.Sign(_package, comment));

        result.Rejection.Should().Be(expected);
    }

    [Fact]
    public async Task CommentKeysInAnyOrder_AreAccepted()
    {
        var result = await Verify(_key.Sign(_package, "rid=linux-x64 version=1.3.0 product=backuphub-agent"));

        result.Accepted.Should().BeTrue(result.ReasonCode);
    }

    [Fact]
    public async Task OlderVersion_IsAccepted_OnlyWhenTheAgentAllowsADowngrade()
    {
        var older = _key.Sign(_package, "product=backuphub-agent version=1.0.0 rid=linux-x64");

        var result = await Verify(older, Expected with { AllowDowngrade = true });

        result.Accepted.Should().BeTrue(result.ReasonCode);
        result.Version.Should().Be("1.0.0");
    }

    [Theory]
    [InlineData("1.3.0-beta.1", UpdateRejection.NotNewer)]
    [InlineData("1.2.9+abcdef", UpdateRejection.None)]
    public async Task CurrentVersionWithASuffix_IsComparedOnItsNumbers(string current, UpdateRejection expected)
    {
        var result = await Verify(_key.Sign(_package, Comment), Expected with { CurrentVersion = current });

        result.Rejection.Should().Be(expected);
    }

    public static TheoryData<string> MalformedSignatures()
    {
        var key = new MinisignTestKey();
        var valid = key.Sign([1, 2, 3], Comment);
        var lines = valid.Split('\n');
        return
        [
            string.Empty,
            "not a signature",
            valid.Replace("untrusted comment: ", "comment: ", StringComparison.Ordinal),
            valid.Replace("trusted comment: product", "product", StringComparison.Ordinal),
            string.Join('\n', lines[0], "@@@" + lines[1][3..], lines[2], lines[3]),
            string.Join('\n', lines[0], lines[1][..^4], lines[2], lines[3]),
            string.Join('\n', lines[0], lines[1], lines[2], lines[3][..^4]),
            string.Join('\n', lines[0], lines[1], lines[2]),
            string.Join('\n', lines[0], lines[1], lines[2], lines[3], "extra line"),
            "untrusted comment: " + new string('x', 5000) + "\n" + string.Join('\n', lines[1..]),
            valid.Replace("trusted comment: product=", "trusted comment: éproduct=", StringComparison.Ordinal),
        ];
    }

    [Theory]
    [MemberData(nameof(MalformedSignatures))]
    public async Task MalformedSignatureFile_IsRefused(string signature)
    {
        var result = await Verify(signature);

        result.Rejection.Should().Be(UpdateRejection.MalformedSignature);
    }

    [Fact]
    public async Task SignatureWithWindowsLineEndings_IsAccepted()
    {
        var result = await Verify(_key.Sign(_package, Comment).Replace("\n", "\r\n", StringComparison.Ordinal));

        result.Accepted.Should().BeTrue(result.ReasonCode);
    }

    [Fact]
    public async Task MalformedSignature_IsRefused_WithoutReadingThePackage()
    {
        var package = new ThrowingStream();

        var result = await Verifier(_key).VerifyAsync(
            package, "nope", new string('0', 64), Expected, TestContext.Current.CancellationToken);

        result.Rejection.Should().Be(UpdateRejection.MalformedSignature);
    }

    [Fact]
    public async Task CommentThatDoesNotFit_IsRefused_WithoutReadingThePackage()
    {
        var signature = _key.Sign(_package, "product=backuphub-agent version=1.3.0 rid=win-x64");

        var result = await Verifier(_key).VerifyAsync(
            new ThrowingStream(), signature, new string('0', 64), Expected, TestContext.Current.CancellationToken);

        result.Rejection.Should().Be(UpdateRejection.WrongPlatform);
    }

    [Fact]
    public async Task Cancellation_IsPropagated()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var act = () => Verifier(_key).VerifyAsync(
            new MemoryStream(_package), _key.Sign(_package, Comment), new string('0', 64), Expected, cancelled.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public void ReasonCodes_AreStableSnakeCase()
    {
        foreach (var rejection in Enum.GetValues<UpdateRejection>())
        {
            new UpdateVerification(rejection, null).ReasonCode.Should().MatchRegex("^[a-z]+(_[a-z]+)*$");
        }

        new UpdateVerification(UpdateRejection.InvalidCommentSignature, null).ReasonCode.Should().Be("invalid_comment_signature");
    }

    private sealed class ThrowingStream : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush() => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) => throw new InvalidOperationException("The package must not be read.");

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public void TestSignature_HasTheMinisignLayout()
    {
        var lines = _key.Sign(_package, Comment).Split('\n');

        Convert.FromBase64String(lines[1]).Should().HaveCount(74);
        Encoding.ASCII.GetString(Convert.FromBase64String(lines[1])[..2]).Should().Be("ED");
        Convert.FromBase64String(lines[3]).Should().HaveCount(64);
        _key.PublicKey.Should().MatchRegex("^RW[A-Za-z0-9+/]{54}$");
    }
}
