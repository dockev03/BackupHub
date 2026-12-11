using BackupHub.Agent.Tools;

namespace BackupHub.Agent.Tests;

public sealed class ResticRequirementTests
{
    [Theory]
    [InlineData("0.16.5", true)]
    [InlineData("0.9.6", true)]
    [InlineData("0.17.0-dev", false)]
    [InlineData("0.17.0", false)]
    [InlineData("0.18.1", false)]
    [InlineData("1.0.0+build.5", false)]
    public void Refusal_FollowsTheMinimumVersion(string version, bool refused) =>
        (ResticRequirement.Refusal(version) is not null).Should().Be(refused);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("unknown")]
    [InlineData("0.17")]
    [InlineData("0.x.1")]
    public void AnUnknownVersion_IsNotRefused(string? version)
    {
        ResticRequirement.TryParse(version, out _).Should().BeFalse();
        ResticRequirement.Refusal(version).Should().BeNull();
    }

    [Fact]
    public void TryParse_KeepsMajorMinorAndPatch()
    {
        ResticRequirement.TryParse("0.17.3-dev", out var version).Should().BeTrue();

        version.Should().Be(new Version(0, 17, 3));
    }
}
