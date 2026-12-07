using System.Net;
using BackupHub.Infrastructure;
using BackupHub.Infrastructure.Persistence;
using BackupHub.Infrastructure.Tls;
using BackupHub.Server.Configuration;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.HttpsPolicy;
using Microsoft.Extensions.Options;

namespace BackupHub.Server.Hosting;

/// <summary>Service registration and request pipeline of the server.</summary>
internal static class ServerSetup
{
    public const string ReadyTag = "ready";

    public static WebApplicationBuilder AddBackupHubServer(this WebApplicationBuilder builder)
    {
        var services = builder.Services;

        services.AddOptions<ServerOptions>().BindConfiguration(ServerOptions.SectionName).ValidateDataAnnotations().ValidateOnStart();
        services.AddOptions<UiOptions>().BindConfiguration(UiOptions.SectionName).ValidateDataAnnotations().ValidateOnStart();
        services.AddSingleton<IValidateOptions<ServerOptions>, ServerOptionsValidator>();
        services.AddSingleton<IValidateOptions<UiOptions>, UiOptionsValidator>();

        var connectionString = builder.Configuration.GetConnectionString("Default");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException("ConnectionStrings:Default is required.");
        }

        services.AddBackupHubPersistence(connectionString);
        services.AddHealthChecks().AddDbContextCheck<BackupHubDbContext>(tags: [ReadyTag]);

        services.AddSingleton(sp =>
        {
            var server = sp.GetRequiredService<IOptions<ServerOptions>>().Value;
            var ui = sp.GetRequiredService<IOptions<UiOptions>>().Value;
            return TlsSetup.CreateSettings(server, ui, builder.Environment.ContentRootPath);
        });
        services.AddSingleton<TlsCertificateProvider>();

        services.AddOptions<ForwardedHeadersOptions>().Configure<IOptions<ServerOptions>>((forwarded, server) =>
        {
            forwarded.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            // Explicit list only (S2, S18): the framework defaults (loopback) are removed too.
            forwarded.KnownProxies.Clear();
            forwarded.KnownIPNetworks.Clear();
            foreach (var entry in ConfigurationLists.Split(server.Value.TrustedProxies))
            {
                if (IPAddress.TryParse(entry, out var address))
                {
                    forwarded.KnownProxies.Add(address);
                }
                else
                {
                    forwarded.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(entry));
                }
            }
        });

        services.AddOptions<HttpsRedirectionOptions>().Configure<IOptions<ServerOptions>, IOptions<UiOptions>>((redirect, server, ui) =>
        {
            // The port the browser sees: the public URL's port when it is HTTPS (Docker may remap ports).
            redirect.HttpsPort = server.Value.PublicUrl is { Scheme: "https" } publicUrl ? publicUrl.Port : ui.Value.HttpsPort;
        });

        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            var sp = kestrel.ApplicationServices;
            var ui = sp.GetRequiredService<IOptions<UiOptions>>().Value;
            if (ui.HttpsPort is { } httpsPort)
            {
                var certificate = sp.GetRequiredService<TlsCertificateProvider>().GetCertificate();
                kestrel.ListenAnyIP(httpsPort, listen => listen.UseHttps(certificate));
            }

            if (ui.HttpPort is { } httpPort)
            {
                kestrel.ListenAnyIP(httpPort);
            }
        });

        return builder;
    }

    public static WebApplication UseBackupHubServer(this WebApplication app)
    {
        var ui = app.Services.GetRequiredService<IOptions<UiOptions>>().Value;

        app.UseForwardedHeaders();
        app.UseMiddleware<SecurityHeadersMiddleware>();
        if (!ui.AllowInsecureHttp)
        {
            app.UseHttpsRedirection();
        }

        app.UseSpaStaticFiles();

        app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
        app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains(ReadyTag) });

        app.MapSpaFallback();
        return app;
    }
}
