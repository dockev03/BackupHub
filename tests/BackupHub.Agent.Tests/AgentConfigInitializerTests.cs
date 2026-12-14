using System.Text.Json;
using BackupHub.Agent.Configuration;
using BackupHub.Agent.Hosting;
using Microsoft.Extensions.Configuration;

namespace BackupHub.Agent.Tests;

/// <summary>
/// Phase 09, sub-step 09c: <c>init</c> writes the first agent.json of the Windows installer, never overwrites one
/// (an upgrade keeps the configuration) and only writes what the agent accepts.
/// </summary>
public sealed class AgentConfigInitializerTests : IDisposable
{
    private static readonly string Fingerprint = string.Join(':', Enumerable.Repeat("AB", 32));

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "bh-init-" + Guid.NewGuid().ToString("N"));

    private string ConfigPath => Path.Combine(_folder, "agent.json");

    private static string Root(string name) => OperatingSystem.IsWindows() ? @"D:\" + name : "/srv/" + name;

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    [Fact]
    public void NewConfiguration_IsWrittenAndLoadsAsValidOptions()
    {
        var settings = new AgentInitSettings("https://192.168.1.10:9443/", Fingerprint, [Root("Data"), Root("Photos")]);

        AgentConfigInitializer.Initialize(ConfigPath, settings, out var failures).Should().Be(AgentInitOutcome.Written);

        failures.Should().BeEmpty();
        var options = new AgentOptions();
        new ConfigurationBuilder().AddJsonFile(ConfigPath).Build().Bind(options);
        new AgentOptionsValidator().Validate(null, options).Succeeded.Should().BeTrue();
        options.ServerUrl.Should().Be(new Uri("https://192.168.1.10:9443"));
        options.CaFingerprint.Should().Be(string.Concat(Enumerable.Repeat("ab", 32)));
        options.DataDirectory.Should().Be(Path.Combine(_folder, "data"));
        options.RestoreDirectory.Should().Be(Path.Combine(_folder, "data", "restore"));
        options.AllowedRoots.Should().Equal(Root("Data"), Root("Photos"));
        options.ResticPath.Should().BeNull("the agent takes the tools installed next to it");
        Directory.Exists(options.RestoreDirectory).Should().BeTrue();
    }

    [Fact]
    public void NewConfiguration_HoldsOnlyTheExpectedKeys()
    {
        AgentConfigInitializer.Initialize(ConfigPath, new AgentInitSettings("https://srv:9443", Fingerprint, []), out _);

        using var document = JsonDocument.Parse(File.ReadAllText(ConfigPath));
        document.RootElement.EnumerateObject().Select(property => property.Name).Should()
            .BeEquivalentTo("serverUrl", "caFingerprint", "dataDirectory", "allowedRoots", "restoreDirectory");
        document.RootElement.GetProperty("allowedRoots").GetArrayLength().Should().Be(0);
        File.Exists(ConfigPath + ".tmp").Should().BeFalse();
    }

    [Fact]
    public void ExistingConfiguration_IsKeptByteForByte()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(ConfigPath, "{ \"serverUrl\": \"https://old:9443\" }");

        var outcome = AgentConfigInitializer.Initialize(ConfigPath, new AgentInitSettings("https://new:9443", Fingerprint, []), out var failures);

        outcome.Should().Be(AgentInitOutcome.Kept);
        failures.Should().BeEmpty();
        File.ReadAllText(ConfigPath).Should().Be("{ \"serverUrl\": \"https://old:9443\" }");
    }

    [Fact]
    public void ExistingConfiguration_IsKeptEvenWithInvalidValues()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(ConfigPath, "{}");

        AgentConfigInitializer.Initialize(ConfigPath, new AgentInitSettings("not a url", "xyz", []), out _)
            .Should().Be(AgentInitOutcome.Kept);
    }

    [Theory]
    [InlineData("http://srv:9443", "fingerprint")]
    [InlineData("https://srv:9443/path", "fingerprint")]
    [InlineData("https://user:pass@srv:9443", "fingerprint")]
    [InlineData("not a url", "fingerprint")]
    [InlineData("https://srv:9443", "abcd")]
    [InlineData("https://srv:9443", "relative")]
    public void InvalidValues_WriteNothing(string server, string invalid)
    {
        var fingerprint = invalid == "abcd" ? "abcd" : Fingerprint;
        IReadOnlyList<string> roots = invalid == "relative" ? ["Data"] : [];

        var outcome = AgentConfigInitializer.Initialize(ConfigPath, new AgentInitSettings(server, fingerprint, roots), out var failures);

        outcome.Should().Be(AgentInitOutcome.Invalid);
        failures.Should().NotBeEmpty();
        File.Exists(ConfigPath).Should().BeFalse();
    }

    [Fact]
    public void TooManyRoots_AreRefused()
    {
        var roots = Enumerable.Range(0, AgentOptionsValidator.MaxAllowedRoots + 1).Select(index => Root("r" + index)).ToList();

        AgentConfigInitializer.Initialize(ConfigPath, new AgentInitSettings("https://srv:9443", Fingerprint, roots), out _)
            .Should().Be(AgentInitOutcome.Invalid);
    }

    [Fact]
    public void Configuration_IsReadableByItsOwnerOnly()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows: the installer restricts the parent _folder, the files inherit its ACL.");
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        AgentConfigInitializer.Initialize(ConfigPath, new AgentInitSettings("https://srv:9443", Fingerprint, []), out _);

        File.GetUnixFileMode(ConfigPath).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        new DirectoryInfo(Path.Combine(_folder, "data")).UnixFileMode.Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
}
