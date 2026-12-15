using BackupHub.Application.Agents;
using BackupHub.Application.Tenants;
using BackupHub.Application.Updates;
using BackupHub.Infrastructure.Agents;
using BackupHub.Infrastructure.Pki;
using BackupHub.Infrastructure.Tenants;
using BackupHub.Infrastructure.Updates;
using Microsoft.Extensions.DependencyInjection;

namespace BackupHub.Infrastructure;

public static class AgentsServiceCollectionExtensions
{
    /// <summary>
    /// Internal CA, agents channel certificate, enrollment tokens, the <c>Enroll</c> use case, the agents' presence,
    /// revocation, the agent updates (10b-2), the registry of open streams (and the requests sent on them) and the presence events.
    /// </summary>
    public static IServiceCollection AddBackupHubAgents(this IServiceCollection services, Func<IServiceProvider, CertificateAuthoritySettings> settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        services.AddSingleton(settings);
        services.AddSingleton<InternalCertificateAuthority>();
        services.AddSingleton<ICertificateAuthority>(sp => sp.GetRequiredService<InternalCertificateAuthority>());
        services.AddSingleton<AgentChannelCertificateProvider>();
        services.AddScoped<IPlatformAgentDirectory, PlatformAgentDirectory>();
        services.AddScoped<IEnrollmentTokens, EfEnrollmentTokens>();
        services.AddScoped<IAgentEnrollment, EfAgentEnrollment>();
        services.AddScoped<IAgentPresence, EfAgentPresence>();
        services.AddScoped<IAgentCertificateRenewal, EfAgentCertificateRenewal>();
        services.AddScoped<IAgentRevocation, EfAgentRevocation>();
        services.AddScoped<IAgentDirectory, EfAgentDirectory>();
        services.AddScoped<IAgentLabels, EfAgentLabels>();
        services.AddScoped<IDockerDiscoveries, EfDockerDiscoveries>();
        services.AddScoped<IAgentUpdates, EfAgentUpdates>();
        services.AddScoped<IAgentUpdateDispatcher, AgentUpdateDispatcher>();
        services.AddScoped<IAgentUpdateRollouts, EfAgentUpdateRollouts>();
        services.AddSingleton<AgentUpdateRolloutRunner>();
        services.AddSingleton<IAgentUpdateRolloutSignal>(sp => sp.GetRequiredService<AgentUpdateRolloutRunner>());
        services.AddHostedService(sp => sp.GetRequiredService<AgentUpdateRolloutRunner>());
        services.AddSingleton<AgentEventHub>();
        services.AddSingleton<IAgentEvents>(sp => sp.GetRequiredService<AgentEventHub>());
        services.AddSingleton<ConnectedAgents>();
        services.AddSingleton<IConnectedAgents>(sp => sp.GetRequiredService<ConnectedAgents>());
        services.AddSingleton<IAgentCommands>(sp => sp.GetRequiredService<ConnectedAgents>());
        services.AddSingleton<IAgentSecretGrants>(sp => sp.GetRequiredService<ConnectedAgents>());
        return services;
    }
}
