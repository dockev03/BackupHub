using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BackupHub.Agent.Enrollment;
using BackupHub.Agent.Identity;
using Grpc.Net.Client;

namespace BackupHub.Agent.Connection;

/// <summary>
/// The gRPC channel of an enrolled agent (mTLS): it presents its certificate and trusts only the server signed by the
/// CA pinned at enrolment (<c>identity/ca.crt</c>), whose name matches the address.
/// </summary>
public static class AgentChannelFactory
{
    /// <summary>HTTP/2 PING after this much silence, so that a dead link is noticed between heartbeats.</summary>
    public static readonly TimeSpan KeepAlivePingDelay = TimeSpan.FromSeconds(15);

    /// <summary>No answer to a PING within this delay closes the connection.</summary>
    public static readonly TimeSpan KeepAlivePingTimeout = TimeSpan.FromSeconds(5);

    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);

    public const int MaxMessageSize = 4 * 1024 * 1024;

    public static GrpcChannel Create(Uri serverUrl, AgentIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(serverUrl);
        ArgumentNullException.ThrowIfNull(identity);
        var pinned = identity.Ca.GetCertHash(HashAlgorithmName.SHA256);
        var certificate = identity.Certificate;
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = ConnectTimeout,
            KeepAlivePingDelay = KeepAlivePingDelay,
            KeepAlivePingTimeout = KeepAlivePingTimeout,
            KeepAlivePingPolicy = HttpKeepAlivePingPolicy.Always,
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, server, _, errors) => AgentEnroller.IsTrustedServer(server, errors, pinned),
                ClientCertificates = new X509CertificateCollection { certificate },
                LocalCertificateSelectionCallback = (_, _, _, _, _) => certificate,
            },
        };
        return GrpcChannel.ForAddress(serverUrl, new GrpcChannelOptions
        {
            HttpHandler = handler,
            DisposeHttpClient = true,
            MaxReceiveMessageSize = MaxMessageSize,
            MaxSendMessageSize = MaxMessageSize,
        });
    }
}
