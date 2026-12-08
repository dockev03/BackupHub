using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BackupHub.Contracts;
using BackupHub.Contracts.V1;
using Google.Protobuf;
using Grpc.Net.Client;

namespace BackupHub.Server.IntegrationTests.Infrastructure;

/// <summary>Certificate requests as an agent would make them, honest or not.</summary>
public static class TestCsr
{
    public static byte[] Ecdsa(ECCurve? curve = null, string subject = "CN=requested-by-agent")
    {
        using var key = ECDsa.Create(curve ?? ECCurve.NamedCurves.nistP256);
        return new CertificateRequest(subject, key, HashAlgorithmName.SHA256).CreateSigningRequest();
    }

    public static byte[] Rsa(int keySize)
    {
        using var key = RSA.Create(keySize);
        return new CertificateRequest("CN=requested-by-agent", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSigningRequest();
    }

    /// <summary>A request whose signature does not match its content (the sender does not hold the key).</summary>
    public static byte[] Tampered()
    {
        var csr = Ecdsa();
        csr[^1] ^= 0x01;
        return csr;
    }
}

/// <summary>
/// A gRPC client of the agents channel that trusts nothing blindly, as the agent does before enrolment: the server
/// must present the CA with the expected fingerprint (<see cref="AgentChannelTrust"/>) and its name must match.
/// </summary>
public sealed class AgentChannelClient : IDisposable
{
    private AgentChannelClient(GrpcChannel channel) => Channel = channel;

    public GrpcChannel Channel { get; }

    public Enrollment.EnrollmentClient Enrollment => new(Channel);

    /// <summary>The CA found with the expected fingerprint, once a call has been made.</summary>
    public X509Certificate2? PinnedCa { get; private set; }

    public static AgentChannelClient Create(string host, int port, string caFingerprint)
    {
        AgentChannelClient? client = null;
        var expected = AgentChannelTrust.ParseFingerprint(caFingerprint);
        var handler = new SocketsHttpHandler
        {
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
                {
                    // Chain errors are expected (the CA is not in the OS store); a name mismatch is not.
                    if (certificate is null || (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != SslPolicyErrors.None)
                    {
                        return false;
                    }

                    using var server = new X509Certificate2(certificate);
                    var ca = AgentChannelTrust.FindPinnedCa(server, expected);
                    if (ca is null)
                    {
                        return false;
                    }

                    client!.PinnedCa = ca;
                    return true;
                },
            },
        };
        var channel = GrpcChannel.ForAddress(new Uri($"https://{host}:{port}"), new GrpcChannelOptions { HttpHandler = handler, DisposeHttpClient = true });
        client = new AgentChannelClient(channel);
        return client;
    }

    public static EnrollRequest Request(string token, byte[]? csr = null, string hostname = "vps-01") => new()
    {
        EnrollmentToken = token,
        CsrDer = ByteString.CopyFrom(csr ?? TestCsr.Ecdsa()),
        Info = new AgentInfo
        {
            Hostname = hostname,
            Os = "linux",
            OsVersion = "Debian 13",
            Arch = "x64",
            AgentVersion = "0.2.0",
        },
    };

    public void Dispose()
    {
        Channel.Dispose();
        PinnedCa?.Dispose();
    }
}
