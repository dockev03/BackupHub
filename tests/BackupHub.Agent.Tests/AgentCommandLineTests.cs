using BackupHub.Agent.Hosting;

namespace BackupHub.Agent.Tests;

/// <summary>The enrollment token never travels as an argument (visible to other users in the process list).</summary>
public sealed class AgentCommandLineTests
{
    [Fact]
    public void Run_IsTheDefaultCommand()
    {
        AgentCommandLine.TryParse(["--config", "agent.json"], out var commandLine, out _).Should().BeTrue();

        commandLine.Should().Be(new AgentCommandLine(AgentVerb.Run, "agent.json", false));
    }

    [Fact]
    public void Enroll_AcceptsTheTokenOnStandardInput()
    {
        AgentCommandLine.TryParse(["enroll", "--config", "agent.json", "--token-stdin"], out var commandLine, out _).Should().BeTrue();

        commandLine.Should().Be(new AgentCommandLine(AgentVerb.Enroll, "agent.json", true));
    }

    [Theory]
    [InlineData("enroll", "--config", "agent.json", "--token", "secret")]
    [InlineData("enroll", "--config", "agent.json", "--token=secret")]
    public void TokenAsArgument_IsRefused(params string[] args)
    {
        AgentCommandLine.TryParse(args, out _, out var error).Should().BeFalse();

        error.Should().Contain(AgentCommandLine.TokenEnvironmentVariable).And.NotContain("secret");
    }

    [Theory]
    [InlineData("enroll")]
    [InlineData("run", "--config")]
    [InlineData("backup", "--config", "agent.json")]
    [InlineData("run", "--config", "agent.json", "--token-stdin")]
    [InlineData("--config", "agent.json", "--verbose")]
    public void InvalidCommandLines_AreRefused(params string[] args)
    {
        AgentCommandLine.TryParse(args, out var commandLine, out var error).Should().BeFalse();

        commandLine.Should().BeNull();
        error.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void Token_FromStandardInput_IsTrimmed()
    {
        var commandLine = new AgentCommandLine(AgentVerb.Enroll, "agent.json", TokenFromStdin: true);

        commandLine.ReadToken(new StringReader("  abc-123 \n")).Should().Be("abc-123");
        commandLine.ReadToken(new StringReader(string.Empty)).Should().BeNull();
    }
}
