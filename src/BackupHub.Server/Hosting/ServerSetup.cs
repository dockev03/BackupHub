using System.Net;
using System.Security.Authentication;
using System.Text.Json.Serialization;
using BackupHub.Infrastructure;
using BackupHub.Infrastructure.Agents;
using BackupHub.Infrastructure.Alerts;
using BackupHub.Infrastructure.Branding;
using BackupHub.Infrastructure.Jobs;
using BackupHub.Infrastructure.Persistence;
using BackupHub.Infrastructure.Pki;
using BackupHub.Infrastructure.Tls;
using BackupHub.Server.Admin;
using BackupHub.Server.Agents;
using BackupHub.Server.Alerts;
using BackupHub.Server.Audit;
using BackupHub.Server.Auth;
using BackupHub.Server.Branding;
using BackupHub.Server.Configuration;
using BackupHub.Server.Dashboard;
using BackupHub.Server.Databases;
using BackupHub.Server.Destinations;
using BackupHub.Server.Events;
using BackupHub.Server.Jobs;
using BackupHub.Server.Maintenance;
using BackupHub.Server.Notifications;
using BackupHub.Server.Restores;
using BackupHub.Server.Setup;
using BackupHub.Server.Updates;
using BackupHub.Server.Users;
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
        services.AddOptions<AgentsOptions>().BindConfiguration(AgentsOptions.SectionName).ValidateDataAnnotations().ValidateOnStart();
        services.AddSingleton<IValidateOptions<AgentsOptions>, AgentsOptionsValidator>();
        services.AddOptions<RunsOptions>().BindConfiguration(RunsOptions.SectionName).ValidateDataAnnotations().ValidateOnStart();
        services.AddOptions<Infrastructure.Maintenance.MaintenanceOptions>()
            .BindConfiguration(Infrastructure.Maintenance.MaintenanceOptions.SectionName).ValidateDataAnnotations().ValidateOnStart();
        services.AddOptions<StorageOptions>().BindConfiguration(StorageOptions.SectionName).ValidateDataAnnotations().ValidateOnStart();
        services.AddOptions<Infrastructure.Updates.UpdatesOptions>()
            .BindConfiguration(Infrastructure.Updates.UpdatesOptions.SectionName).ValidateDataAnnotations().ValidateOnStart()
            .PostConfigure<IOptions<ServerOptions>>((updates, server) => updates.PackageDirectory = Path.GetFullPath(
                string.IsNullOrWhiteSpace(updates.PackageDirectory) ? Path.Combine(server.Value.DataDirectory, "updates") : updates.PackageDirectory,
                builder.Environment.ContentRootPath));
        services.AddSingleton<ServerEventsLimiter>();

        var connectionString = builder.Configuration.GetConnectionString("Default");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException("ConnectionStrings:Default is required.");
        }

        services.AddBackupHubPersistence(connectionString);
        services.AddHealthChecks().AddDbContextCheck<BackupHubDbContext>(tags: [ReadyTag]);
        services.AddBackupHubBranding();
        services.AddBackupHubAuth(builder.Configuration, builder.Environment);
        services.AddSingleton<SetupTokenService>();
        // Hosted after the migrator (which runs in StartingAsync): both read the database.
        services.AddHostedService(sp => sp.GetRequiredService<SetupTokenService>());
        services.AddHostedService<InsecureHttpAuditor>();
        services.ConfigureHttpJsonOptions(json => json.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

        services.AddSingleton(sp =>
        {
            var server = sp.GetRequiredService<IOptions<ServerOptions>>().Value;
            var ui = sp.GetRequiredService<IOptions<UiOptions>>().Value;
            return TlsSetup.CreateSettings(server, ui, builder.Environment.ContentRootPath);
        });
        services.AddSingleton<TlsCertificateProvider>();

        services.AddBackupHubAgents(sp => AgentChannelSetup.CreateSettings(
            sp.GetRequiredService<IOptions<ServerOptions>>().Value,
            sp.GetRequiredService<IOptions<AgentsOptions>>().Value,
            builder.Environment.ContentRootPath,
            sp.GetService<DataProtectionCertificates>()));
        services.AddBackupHubDestinations();
        services.AddBackupHubJobs();
        services.AddBackupHubAlerts();
        services.AddBackupHubConfigurationTransfer();
        services.AddOptions<AlertsOptions>().Configure<IOptions<ServerOptions>>((alerts, server) => alerts.PublicUrl = server.Value.PublicUrl);
        services.AddSingleton<EnrollmentRateLimiter>();
        services.AddSingleton<DirectoryBrowseAuditThrottle>();
        services.AddAgentCertificateAuthentication();
        services.AddGrpc(grpc =>
        {
            grpc.MaxReceiveMessageSize = 4 * 1024 * 1024;
            grpc.EnableDetailedErrors = false;
        });

        services.AddOptions<ForwardedHeadersOptions>().Configure<IOptions<ServerOptions>>((forwarded, server) =>
        {
            // Explicit list only (S2, S18): the framework defaults (loopback) are removed too.
            forwarded.KnownProxies.Clear();
            forwarded.KnownIPNetworks.Clear();
            var proxies = ConfigurationLists.Split(server.Value.TrustedProxies).ToList();
            // With both lists empty the middleware trusts every sender: no proxy declared means no header honoured.
            forwarded.ForwardedHeaders = proxies.Count == 0
                ? ForwardedHeaders.None
                : ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            foreach (var entry in proxies)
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
            // S3: TLS 1.2 minimum, stated rather than left to the system defaults (10c-3).
            kestrel.ConfigureHttpsDefaults(https => https.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13);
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

            AgentChannelSetup.Listen(kestrel, sp.GetRequiredService<IOptions<AgentsOptions>>().Value, sp.GetRequiredService<AgentChannelCertificateProvider>());
        });

        return builder;
    }

    public static WebApplication UseBackupHubServer(this WebApplication app)
    {
        var ui = app.Services.GetRequiredService<IOptions<UiOptions>>().Value;
        var agents = app.Services.GetRequiredService<IOptions<AgentsOptions>>().Value;

        app.UseAgentChannelIsolation(agents.Port);
        app.UseForwardedHeaders();
        app.UseMiddleware<SecurityHeadersMiddleware>();
        if (!ui.AllowInsecureHttp)
        {
            app.UseHttpsRedirection();
        }

        app.UseSpaStaticFiles();
        app.UseRouting();
        app.UseBackupHubAuth();

        app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false }).AllowAnonymous();
        app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains(ReadyTag) }).AllowAnonymous();

        app.MapAuthEndpoints();
        app.MapSetupEndpoints();
        app.MapUserEndpoints();
        app.MapActivationEndpoints();
        app.MapAuditEndpoints();
        app.MapBrandingEndpoints();
        app.MapServerInfoEndpoints();
        app.MapEnrollmentTokenEndpoints();
        app.MapAgentEndpoints();
        app.MapDockerEndpoints();
        app.MapDatabaseEndpoints();
        app.MapDatabaseRestoreEndpoints();
        app.MapFileRestoreEndpoints();
        app.MapAgentUpdateEndpoints();
        app.MapDestinationEndpoints();
        app.MapJobEndpoints();
        app.MapJobTemplateEndpoints();
        app.MapConfigurationEndpoints();
        app.MapAlertEndpoints();
        app.MapNotificationEndpoints();
        app.MapDashboardEndpoints();
        app.MapScheduleEndpoints();
        app.MapRunEndpoints();
        app.MapSnapshotEndpoints();
        app.MapRepositoryEndpoints();
        app.MapStorageEndpoints();
        app.MapMaintenanceEndpoints();
        app.MapServerEventsEndpoints();
        // Reached without a client certificate nor a session; the token is the credential (S3).
        app.MapGrpcService<EnrollmentGrpcService>().AllowAnonymous();
        // Client certificate of an active agent, checked against the internal CA and the database (S3).
        app.MapGrpcService<AgentGatewayGrpcService>().RequireAuthorization(AgentCertificateAuthentication.Policy);

        app.MapSpaFallback();
        return app;
    }
}
