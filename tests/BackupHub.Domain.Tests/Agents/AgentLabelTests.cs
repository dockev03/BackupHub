using BackupHub.Domain.Agents;

namespace BackupHub.Domain.Tests.Agents;

public sealed class AgentLabelTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Create_TrimsTheName_AndDefaultsTheColour()
    {
        var label = AgentLabel.Create(Guid.NewGuid(), AgentLabelKind.Group, "  Production  ", null, Now);

        label.Name.Should().Be("Production");
        label.Color.Should().Be(AgentLabel.DefaultColor);
        label.Kind.Should().Be(AgentLabelKind.Group);
        label.CreatedAt.Should().Be(Now);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    [InlineData("a\nb")]
    [InlineData("tab\there")]
    public void Name_Invalid_IsRefused(string? name)
    {
        AgentLabel.TryNormalizeName(name, out _, out var error).Should().BeFalse();
        error.Should().NotBeEmpty();
        var create = () => AgentLabel.Create(Guid.NewGuid(), AgentLabelKind.Tag, name!, null, Now);
        create.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Name_AtTheLimit_IsAccepted_AndOneMoreIsRefused()
    {
        AgentLabel.TryNormalizeName(new string('a', AgentLabel.NameMaxLength), out _, out _).Should().BeTrue();
        AgentLabel.TryNormalizeName(new string('a', AgentLabel.NameMaxLength + 1), out _, out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("#ff0000")]
    [InlineData("rgb(0,0,0)")]
    [InlineData("purple")]
    [InlineData("var(--x)")]
    public void Colour_OutsideThePalette_IsRefused(string color)
    {
        AgentLabel.TryNormalizeColor(color, out _, out var error).Should().BeFalse();
        error.Should().Contain("blue");
    }

    [Theory]
    [InlineData("Blue", "blue")]
    [InlineData(" orange ", "orange")]
    [InlineData("", "gray")]
    [InlineData(null, "gray")]
    public void Colour_InThePalette_IsNormalized(string? color, string expected)
    {
        AgentLabel.TryNormalizeColor(color, out var normalized, out _).Should().BeTrue();
        normalized.Should().Be(expected);
    }

    [Fact]
    public void Update_ChangesNameAndColour()
    {
        var label = AgentLabel.Create(Guid.NewGuid(), AgentLabelKind.Tag, "db", "blue", Now);

        label.Update("databases", "green");

        label.Name.Should().Be("databases");
        label.Color.Should().Be("green");
    }

    [Fact]
    public void Create_WithAnUnknownKind_Throws()
    {
        var create = () => AgentLabel.Create(Guid.NewGuid(), (AgentLabelKind)42, "x", null, Now);
        create.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void Agent_Rename_TrimsAndReportsAChange()
    {
        var description = AgentDescription.TryCreate("vps-01", "linux", "Debian 13", "x64", "0.2.0", "", null, out _)!;
        var agent = Agent.Enroll(Guid.NewGuid(), description, Now);

        agent.Rename("  Serveur web  ").Should().BeTrue();
        agent.Name.Should().Be("Serveur web");
        agent.Rename("Serveur web").Should().BeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("a\u0000b")]
    public void Agent_Rename_Invalid_IsRefused(string name)
    {
        var description = AgentDescription.TryCreate("vps-01", "linux", "Debian 13", "x64", "0.2.0", "", null, out _)!;
        var agent = Agent.Enroll(Guid.NewGuid(), description, Now);

        Agent.TryNormalizeName(name, out _, out _).Should().BeFalse();
        var rename = () => agent.Rename(name);
        rename.Should().Throw<ArgumentException>();
        agent.Name.Should().Be("vps-01");
    }

    [Fact]
    public void Agent_Name_AboveTheLimit_IsRefused()
    {
        Agent.TryNormalizeName(new string('a', Agent.NameMaxLength + 1), out _, out _).Should().BeFalse();
    }
}
