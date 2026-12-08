using BackupHub.Domain.Agents;

namespace BackupHub.Domain.Tests.Agents;

public sealed class AgentTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);

    private static AgentDescription Describe(
        string? hostname = "vps-01",
        string? os = "linux",
        string? arch = "x64",
        string? agentVersion = "0.2.0",
        string? resticVersion = "",
        string? osVersion = "Debian 13")
    {
        var description = AgentDescription.TryCreate(hostname, os, osVersion, arch, agentVersion, resticVersion, null, out var error);
        description.Should().NotBeNull(error);
        return description!;
    }

    [Fact]
    public void Enroll_IsActiveAndNamedAfterTheHost()
    {
        var agent = Agent.Enroll(Guid.NewGuid(), Describe(), Now);

        agent.Status.Should().Be(AgentStatus.Active);
        agent.Name.Should().Be("vps-01");
        agent.Os.Should().Be("linux");
        agent.ResticVersion.Should().BeEmpty();
        agent.EnrolledAt.Should().Be(Now);
        agent.LastSeenAt.Should().BeNull();
    }

    [Theory]
    [InlineData("", "linux", "x64", "0.2.0", "hostname")]
    [InlineData("host\nname", "linux", "x64", "0.2.0", "hostname")]
    [InlineData("host", "freebsd", "x64", "0.2.0", "os")]
    [InlineData("host", "Linux", "x64", "0.2.0", "os")]
    [InlineData("host", "linux", "riscv64", "0.2.0", "arch")]
    [InlineData("host", "linux", "x64", "", "agentVersion")]
    [InlineData("host", "linux", "x64", "0.2.0\u0007", "version")]
    public void Description_RefusesUnexpectedValues(string hostname, string os, string arch, string agentVersion, string expected)
    {
        var description = AgentDescription.TryCreate(hostname, os, "", arch, agentVersion, "", "", out var error);

        description.Should().BeNull();
        error.Should().Be(expected);
    }

    [Fact]
    public void Description_RefusesTooLongValues()
    {
        AgentDescription.TryCreate(new string('h', AgentDescription.HostnameMaxLength + 1), "linux", "", "x64", "1", "", "", out var hostError).Should().BeNull();
        AgentDescription.TryCreate("h", "linux", new string('v', AgentDescription.VersionMaxLength + 1), "x64", "1", "", "", out var versionError).Should().BeNull();

        hostError.Should().Be("hostname");
        versionError.Should().Be("version");
    }

    [Fact]
    public void Certificate_NormalizesHexAndChecksTheValidity()
    {
        var thumbprint = new string('a', AgentCertificate.ThumbprintLength);
        var certificate = AgentCertificate.Create(Guid.NewGuid(), Guid.NewGuid(), thumbprint, "0a1b", Now, Now.AddDays(90));

        certificate.Thumbprint.Should().Be(thumbprint.ToUpperInvariant());
        certificate.SerialNumber.Should().Be("0A1B");
        certificate.RevokedAt.Should().BeNull();
        var backwards = () => AgentCertificate.Create(Guid.NewGuid(), Guid.NewGuid(), thumbprint, "01", Now, Now);
        backwards.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Revoke_IsFinalAndReportsTheFirstCallOnly()
    {
        var agent = Agent.Enroll(Guid.NewGuid(), Describe(), Now);

        agent.Revoke().Should().BeTrue();
        agent.Status.Should().Be(AgentStatus.Revoked);
        agent.Revoke().Should().BeFalse();
        agent.Status.Should().Be(AgentStatus.Revoked);
    }
}
