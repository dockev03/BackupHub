using System.Runtime.InteropServices;
using BackupHub.Agent.Enrollment;

namespace BackupHub.Agent.Tests;

/// <summary>What the agent says about its machine fits what the server accepts (02a-1, AgentDescription).</summary>
public sealed class AgentInfoFactoryTests
{
    [Fact]
    public void Info_DescribesThisMachine()
    {
        var info = AgentInfoFactory.Create();

        info.Hostname.Should().NotBeNullOrWhiteSpace();
        info.Hostname.Length.Should().BeLessThanOrEqualTo(AgentInfoFactory.MaxHostnameLength);
        info.Os.Should().BeOneOf("linux", "windows", "macos");
        info.Arch.Should().BeOneOf("x64", "arm64");
        info.OsVersion.Length.Should().BeLessThanOrEqualTo(AgentInfoFactory.MaxVersionLength);
        info.AgentVersion.Should().NotBeNullOrWhiteSpace().And.NotContain("+");
        info.ResticVersion.Should().BeEmpty();
        info.RcloneVersion.Should().BeEmpty();
    }

    [Theory]
    [InlineData(Architecture.X64, "x64")]
    [InlineData(Architecture.Arm64, "arm64")]
    [InlineData(Architecture.X86, "x86")]
    public void Architecture_UsesTheProtocolNames(Architecture architecture, string expected)
    {
        AgentInfoFactory.Architecture(architecture).Should().Be(expected);
    }

    [Fact]
    public void Clean_RemovesControlCharactersAndTruncates()
    {
        AgentInfoFactory.Clean(" host\u0000\u001b[31mname\n ", 255).Should().Be("host[31mname");
        AgentInfoFactory.Clean(new string('a', 300), 64).Should().HaveLength(64);
    }
}
