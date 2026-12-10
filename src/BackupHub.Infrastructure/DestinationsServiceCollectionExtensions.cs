using BackupHub.Application.Destinations;
using BackupHub.Infrastructure.Destinations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace BackupHub.Infrastructure;

public static class DestinationsServiceCollectionExtensions
{
    /// <summary>Destinations and their Google OAuth flow (typed options validated at startup).</summary>
    public static IServiceCollection AddBackupHubDestinations(this IServiceCollection services)
    {
        services.AddOptions<GoogleOAuthOptions>().BindConfiguration(GoogleOAuthOptions.SectionName).ValidateDataAnnotations().ValidateOnStart();
        services.AddSingleton<IValidateOptions<GoogleOAuthOptions>, GoogleOAuthOptionsValidator>();
        services.AddSingleton<OAuthStateProtector>();
        services.AddHttpClient<GoogleTokenClient>(GoogleTokenClient.HttpClientName, client =>
            {
                client.MaxResponseContentBufferSize = GoogleTokenClient.MaxResponseBytes;
                // The per-request timeout is applied by the client; this one only guards against a hung connection.
                client.Timeout = TimeSpan.FromMinutes(2);
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
        services.AddScoped<IDestinations, EfDestinations>();
        services.AddScoped<IDestinationOAuth, DestinationOAuth>();
        services.AddScoped<IDestinationSecrets, EfDestinationSecrets>();
        return services;
    }
}
