using System.Net;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Authentication.Certificate;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;

namespace BackupHub.Spike.Server;

/// <summary>
/// Builds the spike gRPC host: Kestrel terminates TLS on a dedicated port, asks for a client
/// certificate without requiring it at the TLS layer, and the certificate authentication
/// handler validates it against the internal CA only.
/// </summary>
public static class SpikeServerHost
{
    public static WebApplication Build(X509Certificate2 serverCertificate, X509Certificate2 caRoot, int port = 0, IPAddress? address = null)
    {
        ArgumentNullException.ThrowIfNull(serverCertificate);
        ArgumentNullException.ThrowIfNull(caRoot);

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);

        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.Listen(address ?? IPAddress.Loopback, port, listen =>
            {
                listen.Protocols = HttpProtocols.Http2;
                listen.UseHttps(new HttpsConnectionAdapterOptions
                {
                    ServerCertificate = serverCertificate,
                    // The certificate is optional at the TLS layer so the enrollment RPC stays reachable.
                    ClientCertificateMode = ClientCertificateMode.AllowCertificate,
                    // Chain validation is delegated to the authentication handler (pinned internal CA).
                    ClientCertificateValidation = static (_, _, _) => true,
                });
            });
        });

        builder.Services
            .AddAuthentication(CertificateAuthenticationDefaults.AuthenticationScheme)
            .AddCertificate(options =>
            {
                options.AllowedCertificateTypes = CertificateTypes.Chained;
                options.ChainTrustValidationMode = X509ChainTrustMode.CustomRootTrust;
                options.CustomTrustStore.Add(caRoot);
                options.RevocationMode = X509RevocationMode.NoCheck;
                options.ValidateCertificateUse = true;
                options.ValidateValidityPeriod = true;
                options.Events = new CertificateAuthenticationEvents
                {
                    // The handler answers 403 by default; 401 maps to gRPC Unauthenticated,
                    // which the agent treats as fatal (no retry loop with a bad certificate).
                    OnChallenge = static context =>
                    {
                        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                        context.HandleResponse();
                        return Task.CompletedTask;
                    },
                };
            });
        builder.Services.AddAuthorization();
        builder.Services.AddGrpc();

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGrpcService<SpikeGatewayService>();
        return app;
    }

    /// <summary>Returns the first bound address once the host has started.</summary>
    public static Uri GetAddress(WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()
            ?? throw new InvalidOperationException("Server addresses are not available.");
        return new Uri(addresses.Addresses.First());
    }
}
