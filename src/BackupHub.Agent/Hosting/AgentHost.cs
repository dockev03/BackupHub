using BackupHub.Agent.Configuration;
using BackupHub.Agent.Enrollment;
using BackupHub.Agent.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BackupHub.Agent.Hosting;

/// <summary>
/// The generic host of the agent. Its configuration is <c>agent.json</c> only: neither environment variables nor
/// arguments can widen roots or hooks (SECURITY.md S4).
/// </summary>
public static class AgentHost
{
    public static IHost Build(AgentCommandLine commandLine)
    {
        ArgumentNullException.ThrowIfNull(commandLine);
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings
        {
            EnvironmentName = Environments.Production,
            ContentRootPath = AppContext.BaseDirectory,
        });
        builder.Configuration.AddJsonFile(Path.GetFullPath(commandLine.ConfigPath), optional: false, reloadOnChange: false);

        builder.Logging.AddConfiguration(builder.Configuration.GetSection("Logging"));
        if (commandLine.Verb == AgentVerb.Run)
        {
            builder.Logging.AddJsonConsole();
        }
        else
        {
            builder.Logging.AddSimpleConsole(o => o.SingleLine = true);
        }

        AddAgentServices(builder.Services, builder.Configuration);
        if (commandLine.Verb == AgentVerb.Run)
        {
            builder.Services.AddHostedService<AgentIdentityGate>();
        }

        return builder.Build();
    }

    public static void AddAgentServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<AgentOptions>, AgentOptionsValidator>();
        services.AddOptions<AgentOptions>().Bind(configuration).ValidateOnStart();
        services.AddSingleton<AgentEnroller>();
    }
}

/// <summary>The service refuses to start until the agent is enrolled.</summary>
public sealed partial class AgentIdentityGate(IOptions<AgentOptions> options, ILogger<AgentIdentityGate> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        using var identity = new AgentIdentityStore(options.Value.DataDirectory).Load()
            ?? throw new InvalidOperationException("The agent is not enrolled: run the enroll command first.");
        var notAfter = identity.Certificate.NotAfter.ToUniversalTime();
        LogReady(logger, identity.AgentId, notAfter);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(Level = LogLevel.Information, Message = "Agent {AgentId} ready, certificate valid until {NotAfter:u}")]
    private static partial void LogReady(ILogger logger, Guid agentId, DateTime notAfter);
}
