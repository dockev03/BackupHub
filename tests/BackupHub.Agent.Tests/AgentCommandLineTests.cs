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
    public void UpdateGuard_TakesTheConfigurationOnly()
    {
        AgentCommandLine.TryParse(["update-guard", "--config", "/etc/agent.json"], out var commandLine, out _).Should().BeTrue();

        commandLine.Should().Be(new AgentCommandLine(AgentVerb.UpdateGuard, "/etc/agent.json", false));
        AgentCommandLine.TryParse(["update-guard", "--config", "agent.json", "--token-stdin"], out _, out _).Should().BeFalse();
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
    public void Init_TakesTheServerTheFingerprintAndTheRoots()
    {
        AgentCommandLine.TryParse(
            ["init", "--config", "agent.json", "--server", "https://srv:9443", "--ca-fingerprint", "ab", "--allowed-root", "D:\\Data", "--allowed-root", "E:\\"],
            out var commandLine,
            out _).Should().BeTrue();

        commandLine!.Verb.Should().Be(AgentVerb.Init);
        commandLine.Init!.Server.Should().Be("https://srv:9443");
        commandLine.Init.CaFingerprint.Should().Be("ab");
        commandLine.Init.AllowedRoots.Should().Equal("D:\\Data", "E:\\");
    }

    [Theory]
    [InlineData("init", "--config", "agent.json", "--server", "https://srv:9443")]
    [InlineData("init", "--config", "agent.json", "--ca-fingerprint", "ab")]
    [InlineData("init", "--config", "agent.json", "--server", "https://a", "--server", "https://b", "--ca-fingerprint", "ab")]
    [InlineData("init", "--config", "agent.json", "--server", "https://a", "--ca-fingerprint", "ab", "--allowed-root")]
    [InlineData("init", "--config", "agent.json", "--server", "https://a", "--ca-fingerprint", "ab", "--token-stdin")]
    [InlineData("run", "--config", "agent.json", "--server", "https://a")]
    [InlineData("enroll", "--config", "agent.json", "--allowed-root", "/srv")]
    public void Init_InvalidCommandLines_AreRefused(params string[] args)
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
