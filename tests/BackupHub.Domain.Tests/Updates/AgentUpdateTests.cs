using BackupHub.Domain.Updates;

namespace BackupHub.Domain.Tests.Updates;

/// <summary>Sub-step 10b-2 (F41, S11): what the server reads from a package's signature, and the life of an update.</summary>
public sealed class AgentUpdateTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 18, 0, 0, TimeSpan.Zero);

    private static string Signature(string comment) =>
        $"untrusted comment: signature from minisign secret key\nRUQAAAAA\ntrusted comment: {comment}\nAAAA\n";

    private static AgentUpdatePackage Package(string version = "1.2.0") => AgentUpdatePackage.Create(
        Guid.CreateVersion7(), Guid.NewGuid(), new SignedPackageInfo("backuphub-agent", version, "linux-x64"), 10, new string('a', 64), Signature("x"), Guid.NewGuid(), Now);

    private static AgentUpdate Pending() => AgentUpdate.Request(Guid.CreateVersion7(), Guid.NewGuid(), Guid.NewGuid(), Package(), "1.1.0", Guid.NewGuid(), Now);

    [Fact]
    public void ReadSignature_ReadsTheSignedComment()
    {
        AgentUpdatePackage.ReadSignature(Signature("product=backuphub-agent version=1.2.0 rid=win-x64"))
            .Should().Be(new SignedPackageInfo("backuphub-agent", "1.2.0", "win-x64"));
        AgentUpdatePackage.ReadSignature(Signature("rid=linux-arm64 version=10.0.3 product=acme").Replace("\n", "\r\n", StringComparison.Ordinal))
            .Should().Be(new SignedPackageInfo("acme", "10.0.3", "linux-arm64"));
    }

    [Theory]
    [InlineData("product=backuphub-agent version=1.2 rid=linux-x64")]
    [InlineData("product=backuphub-agent version=1.2.0 rid=freebsd-x64")]
    [InlineData("product=Backup_Hub version=1.2.0 rid=linux-x64")]
    [InlineData("product=backuphub-agent version=1.2.0")]
    [InlineData("product=backuphub-agent version=1.2.0 rid=linux-x64 url=http://evil")]
    [InlineData("product=a product=b version=1.2.0 rid=linux-x64")]
    [InlineData("product=backuphub-agent version=1.2.0;reboot rid=linux-x64")]
    public void ReadSignature_RefusesAnyOtherComment(string comment) =>
        AgentUpdatePackage.ReadSignature(Signature(comment)).Should().BeNull();

    [Fact]
    public void ReadSignature_RefusesWhatIsNotAMinisignFile()
    {
        AgentUpdatePackage.ReadSignature(null).Should().BeNull();
        AgentUpdatePackage.ReadSignature(string.Empty).Should().BeNull();
        AgentUpdatePackage.ReadSignature("trusted comment: product=a version=1.0.0 rid=linux-x64").Should().BeNull();
        AgentUpdatePackage.ReadSignature(Signature("product=a version=1.0.0 rid=linux-x64") + new string('A', 2048)).Should().BeNull();
    }

    [Theory]
    [InlineData("linux", "x64", "linux-x64")]
    [InlineData("linux", "arm64", "linux-arm64")]
    [InlineData("windows", "x64", "win-x64")]
    public void RidOf_NamesThePlatformAsTheSignatureDoes(string os, string arch, string rid) =>
        AgentUpdatePackage.RidOf(os, arch).Should().Be(rid);

    [Fact]
    public void AnUpdate_MovesForwardOnly_AndAFinalStateNeverChanges()
    {
        var update = Pending();
        update.Status.Should().Be(AgentUpdateStatus.Pending);
        update.ToVersion.Should().Be("1.2.0");

        update.Apply(AgentUpdateStatus.Installing, null, Now.AddMinutes(1)).Should().BeTrue();
        update.Apply(AgentUpdateStatus.Downloading, null, Now.AddMinutes(2)).Should().BeFalse();
        update.Status.Should().Be(AgentUpdateStatus.Installing);
        update.LastSeenAt.Should().Be(Now.AddMinutes(1));
        update.Apply(AgentUpdateStatus.Installing, null, Now.AddMinutes(3)).Should().BeFalse();
        update.LastSeenAt.Should().Be(Now.AddMinutes(3), "a repeated event is still news");

        update.Apply(AgentUpdateStatus.RolledBack, "no_reconnection", Now.AddMinutes(4)).Should().BeTrue();
        update.IsFinished.Should().BeTrue();
        update.Reason.Should().Be("no_reconnection");
        update.FinishedAt.Should().Be(Now.AddMinutes(4));

        update.Apply(AgentUpdateStatus.Succeeded, null, Now.AddMinutes(5)).Should().BeFalse();
        update.ObserveVersion("1.2.0", Now.AddMinutes(5)).Should().BeFalse();
        update.Expire(Now.AddHours(5), Now.AddHours(5)).Should().BeFalse();
        update.Status.Should().Be(AgentUpdateStatus.RolledBack);
    }

    [Fact]
    public void TheNewVersionSayingHello_EndsAnUpdateTheAgentTook()
    {
        var update = Pending();
        update.ObserveVersion("1.2.0", Now).Should().BeFalse("a pending update did not reach the agent yet");
        update.Apply(AgentUpdateStatus.Downloading, null, Now);
        update.ObserveVersion("1.1.0", Now).Should().BeFalse();
        update.ObserveVersion("1.2.0", Now.AddMinutes(1)).Should().BeTrue();
        update.Status.Should().Be(AgentUpdateStatus.Succeeded);
        update.Reason.Should().BeNull();
    }

    [Fact]
    public void ASilentUpdate_Expires()
    {
        var update = Pending();
        update.Expire(Now, Now.AddHours(1)).Should().BeFalse("news came at the very limit");
        update.Expire(Now.AddSeconds(1), Now.AddHours(1)).Should().BeTrue();
        update.Status.Should().Be(AgentUpdateStatus.Failed);
        update.Reason.Should().Be("timed_out");
    }

    [Fact]
    public void AReason_IsCutToItsColumn()
    {
        var update = Pending();
        update.Apply(AgentUpdateStatus.Rejected, new string('x', 200), Now);
        update.Reason.Should().HaveLength(AgentUpdate.ReasonMaxLength);
    }
}
