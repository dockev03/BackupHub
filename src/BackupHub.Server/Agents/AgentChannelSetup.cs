using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using BackupHub.Infrastructure.Agents;
using BackupHub.Infrastructure.Pki;
using BackupHub.Server.Auth;
using BackupHub.Server.Configuration;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;

namespace BackupHub.Server.Agents;

/// <summary>
/// The agents channel (ADR-0002): a dedicated port, HTTP/2 only, TLS terminated by Kestrel with a certificate of the
/// internal CA. The client certificate is optional at the TLS layer so that <c>Enroll</c> stays reachable.
/// </summary>
internal static class AgentChannelSetup
{
    /// <summary>gRPC paths of the contract (<c>/package.Service/Method</c>).</summary>
    public const string GrpcPathPrefix = "/backuphub.v1.";

    private static readonly string[] LocalNames = ["localhost", "127.0.0.1", "::1"];

    /// <param name="keyRing">Key ring certificates, which also encrypt the CA and channel keys (S3, S5); null in development only.</param>
    public static CertificateAuthoritySettings CreateSettings(ServerOptions server, AgentsOptions agents, string contentRoot, DataProtectionCertificates? keyRing)
    {
        var names = ConfigurationLists.Split(agents.SubjectAltNames).ToList();
        if (names.Count == 0)
        {
            if (server.PublicUrl is { IsAbsoluteUri: true } publicUrl)
            {
                names.Add(publicUrl.IdnHost);
            }

            names.AddRange(LocalNames.Where(local => !names.Contains(local, StringComparer.OrdinalIgnoreCase)));
        }

        var data = Path.GetFullPath(server.DataDirectory, contentRoot);
        var protection = keyRing is null ? null : new KeyWrapCertificates(keyRing.Current, keyRing.Previous);
        return new CertificateAuthoritySettings(Path.Combine(data, "ca"), Path.Combine(data, "agents-tls"), names, protection);
    }

    public static void Listen(KestrelServerOptions kestrel, AgentsOptions agents, AgentChannelCertificateProvider certificates)
    {
        var certificate = certificates.GetCertificate();
        var ca = certificates.GetCaCertificate();
        kestrel.ListenAnyIP(agents.Port, listen =>
        {
            listen.Protocols = HttpProtocols.Http2;
            listen.UseHttps(new HttpsConnectionAdapterOptions
            {
                ServerCertificate = certificate,
                // S3: TLS 1.2 minimum (these options do not inherit the HTTPS defaults of the UI ports).
                SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                // Sent where the TLS stack allows it (Linux drops a self-signed root): agents read the CA from the
                // certificate's own extension instead (AgentChannelTrust).
                ServerCertificateChain = new X509Certificate2Collection(ca),
                ClientCertificateMode = ClientCertificateMode.AllowCertificate,
                // Client certificates are checked against the internal CA only, never the OS trust store (ADR-0002).
                ClientCertificateValidation = static (_, _, _) => true,
            });
        });
    }

    /// <summary>
    /// Keeps the two surfaces apart: the agents port serves the gRPC contract only, the UI ports never serve it.
    /// Decided on the local port of the connection, which the client cannot choose (unlike the Host header).
    /// </summary>
    public static IApplicationBuilder UseAgentChannelIsolation(this IApplicationBuilder app, int agentsPort) =>
        app.Use(async (context, next) =>
        {
            var onAgentsPort = context.Connection.LocalPort == agentsPort;
            var isGrpc = context.Request.Path.Value?.StartsWith(GrpcPathPrefix, StringComparison.Ordinal) == true;
            if (onAgentsPort != isGrpc)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            await next(context);
        });
}
