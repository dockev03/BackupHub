using BackupHub.Application.Agents;
using BackupHub.Application.Tenants;
using BackupHub.Infrastructure.Agents;
using BackupHub.Infrastructure.Pki;
using BackupHub.Infrastructure.Tenants;
using Microsoft.Extensions.DependencyInjection;

namespace BackupHub.Infrastructure;

public static class AgentsServiceCollectionExtensions
{
    /// <summary>
    /// Internal CA, agents channel certificate, enrollment tokens, the <c>Enroll</c> use case, the agents' presence,
    /// revocation, the registry of open streams (and the requests sent on them) and the presence events.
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
        services.AddSingleton<AgentEventHub>();
        services.AddSingleton<IAgentEvents>(sp => sp.GetRequiredService<AgentEventHub>());
        services.AddSingleton<ConnectedAgents>();
        services.AddSingleton<IConnectedAgents>(sp => sp.GetRequiredService<ConnectedAgents>());
        services.AddSingleton<IAgentCommands>(sp => sp.GetRequiredService<ConnectedAgents>());
        services.AddSingleton<IAgentSecretGrants>(sp => sp.GetRequiredService<ConnectedAgents>());
        return services;
    }
}
