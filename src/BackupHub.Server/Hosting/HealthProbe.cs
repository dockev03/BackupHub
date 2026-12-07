using System.Net.Security;
using BackupHub.Infrastructure.Tls;
using BackupHub.Server.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace BackupHub.Server.Hosting;

/// <summary>
/// <c>--health-probe</c>: the container image has no shell nor curl, so the Docker healthcheck runs the
/// server binary in this mode. It calls <c>/health/live</c> on the loopback and, in HTTPS, accepts only
/// the certificate the server itself uses (pinned, no blanket trust).
/// </summary>
internal static class HealthProbe
{
    public const string Argument = "--health-probe";

    public static async Task<int> RunAsync(string[] args)
    {
        var configuration = new ConfigurationManager();
        configuration.SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: true)
            .AddEnvironmentVariables()
            .AddCommandLine(args.Where(arg => arg != Argument).ToArray());

        var server = configuration.GetSection(ServerOptions.SectionName).Get<ServerOptions>() ?? new ServerOptions();
        var ui = configuration.GetSection(UiOptions.SectionName).Get<UiOptions>() ?? new UiOptions();

        using var handler = new SocketsHttpHandler();
        Uri target;
        if (ui.HttpsPort is { } httpsPort)
        {
            var settings = TlsSetup.CreateSettings(server, ui, AppContext.BaseDirectory);
            using var expected = new TlsCertificateProvider(settings, TimeProvider.System, NullLogger<TlsCertificateProvider>.Instance).TryLoadExisting();
            if (expected is null)
            {
                return 1;
            }

            var expectedHash = expected.GetCertHashString();
            handler.SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                    certificate is not null && string.Equals(certificate.GetCertHashString(), expectedHash, StringComparison.Ordinal),
            };
            target = new Uri($"https://127.0.0.1:{httpsPort}/health/live");
        }
        else
        {
            target = new Uri($"http://127.0.0.1:{ui.HttpPort}/health/live");
        }

        using var client = new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(5) };
        try
        {
            using var response = await client.GetAsync(target).ConfigureAwait(false);
            return response.IsSuccessStatusCode ? 0 : 1;
        }
        catch (HttpRequestException)
        {
            return 1;
        }
        catch (TaskCanceledException)
        {
            return 1;
        }
    }
}
