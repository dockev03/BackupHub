using BackupHub.Agent.Docker;

namespace BackupHub.Agent.Tests.Docker;

/// <summary>Phase 06, sub-step 06a-2: what the daemon reports is checked before it is kept or reported (S9, S10).</summary>
public sealed class DockerNamesTests
{
    public static TheoryData<string> Malicious => new()
    {
        "; rm -rf /", "$(reboot)", "`id`", "db\"; drop", "db'x", "db x", "db|x", "db&x", "db>x", "db\nx", "-rf", "..", "",
    };

    [Theory]
    [MemberData(nameof(Malicious))]
    public void AMaliciousValue_IsNeverAName(string value)
    {
        DockerNames.IsContainerName(value).Should().BeFalse();
        DockerNames.IsComposeProject(value).Should().BeFalse();
        DockerNames.IsImage(value).Should().BeFalse();
        DockerNames.IsContainerId(value).Should().BeFalse();
    }

    [Theory]
    [InlineData("db")]
    [InlineData("shop-db-1")]
    [InlineData("my_app.db")]
    public void DockerNames_AreAccepted(string name)
    {
        DockerNames.IsContainerName(name).Should().BeTrue();
    }

    [Fact]
    public void AContainerId_IsTheFullLowercaseHexadecimalForm()
    {
        DockerNames.IsContainerId(new string('a', 64)).Should().BeTrue();
        DockerNames.IsContainerId(new string('a', 12)).Should().BeFalse();
        DockerNames.IsContainerId(new string('A', 64)).Should().BeFalse();
        DockerNames.IsContainerId(new string('a', 64) + "\n").Should().BeFalse();
    }

    [Theory]
    [InlineData("shop", true)]
    [InlineData("shop_2-prod", true)]
    [InlineData("Shop", false)]
    [InlineData("-shop", false)]
    public void ComposeProjects_FollowComposeRule(string project, bool expected)
    {
        DockerNames.IsComposeProject(project).Should().Be(expected);
    }

    [Theory]
    [InlineData("/srv/shop", true)]
    [InlineData(@"C:\Users\me\shop", true)]
    [InlineData("srv/shop", false)]
    [InlineData("/srv/sh\nop", false)]
    [InlineData("", false)]
    public void WorkingDirs_AreAbsoluteWithoutControlCharacters(string path, bool expected)
    {
        DockerNames.IsWorkingDir(path).Should().Be(expected);
    }
}
