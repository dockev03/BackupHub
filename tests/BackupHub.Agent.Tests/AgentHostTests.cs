using BackupHub.Agent.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;

namespace BackupHub.Agent.Tests;

/// <summary>
/// The service mode integrates with systemd and the Windows service control manager (02b-2a). Under neither, as here,
/// the host keeps the console lifetime; the logs stay JSON whatever the service manager.
/// </summary>
public sealed class AgentHostTests
{
    private static string AgentJson()
    {
        var directory = Directory.CreateTempSubdirectory("bh-agent-host-").FullName;
        var json = $$"""
            {
              "serverUrl": "https://192.168.1.10:9443",
              "caFingerprint": "{{string.Join(':', Enumerable.Repeat("AB", 32))}}",
              "dataDirectory": {{System.Text.Json.JsonSerializer.Serialize(Path.Combine(directory, "data"))}}
            }
            """;
        var path = Path.Combine(directory, "agent.json");
        File.WriteAllText(path, json);
        return path;
    }

    [Fact]
    public void RunVerb_OpensTheLocalPipeOnTheWindowsServiceOnly()
    {
        using var host = AgentHost.Build(new AgentCommandLine(AgentVerb.Run, AgentJson(), TokenFromStdin: false));

        host.Services.GetRequiredService<BackupHub.Agent.Ipc.IpcRequestHandler>().Should().NotBeNull();
        host.Services.GetServices<IHostedService>().OfType<BackupHub.Agent.Ipc.LocalIpcServer>().Any().Should().Be(OperatingSystem.IsWindows());
    }

    [Fact]
    public void RunVerb_OutsideAServiceManager_KeepsTheConsoleLifetimeAndJsonLogs()
    {
        using var host = AgentHost.Build(new AgentCommandLine(AgentVerb.Run, AgentJson(), TokenFromStdin: false));

        host.Services.GetRequiredService<IHostLifetime>().Should().BeOfType<ConsoleLifetime>();
        host.Services.GetRequiredService<IOptions<ConsoleLoggerOptions>>().Value.FormatterName.Should().Be(ConsoleFormatterNames.Json);
    }
}
