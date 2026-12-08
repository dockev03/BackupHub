using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BackupHub.Agent.Configuration;
using BackupHub.Agent.Identity;
using BackupHub.Contracts;
using BackupHub.Contracts.V1;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BackupHub.Agent.Enrollment;

/// <summary>
/// Enrols the agent (PROTOCOL.md, "Enrôlement"): generates the key on the machine, checks the server presents the CA
/// whose fingerprint came with the token (during the TLS handshake, before the token is sent), calls <c>Enroll</c>,
/// checks the answer and stores the identity. The token is never logged nor stored.
/// </summary>
public sealed partial class AgentEnroller(IOptions<AgentOptions> options, ILogger<AgentEnroller> logger)
{
    public static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(30);

    private const int MaxResponseSize = 1024 * 1024;

    /// <exception cref="EnrollmentException">The agent is not enrolled; the reason is in the exception.</exception>
    public async Task<Guid> EnrollAsync(string token, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        var settings = options.Value;
        var store = new AgentIdentityStore(settings.DataDirectory);
        if (store.IsEnrolled)
        {
            throw new EnrollmentException(EnrollmentFailure.AlreadyEnrolled, $"The agent is already enrolled (identity in {store.IdentityDirectory}).");
        }

        var fingerprint = AgentChannelTrust.ParseFingerprint(settings.CaFingerprint);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        // The server ignores the requested subject: the certificate is issued to the agent identifier.
        var csr = new CertificateRequest("CN=agent", key, HashAlgorithmName.SHA256).CreateSigningRequest();

        var serverRejected = false;
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(15),
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
                {
                    var trusted = IsTrustedServer(certificate, errors, fingerprint);
                    serverRejected |= !trusted;
                    return trusted;
                },
            },
        };
        using var channel = GrpcChannel.ForAddress(settings.ServerUrl!, new GrpcChannelOptions
        {
            HttpHandler = handler,
            DisposeHttpClient = true,
            MaxReceiveMessageSize = MaxResponseSize,
        });

        var request = new EnrollRequest
        {
            EnrollmentToken = token,
            CsrDer = ByteString.CopyFrom(csr),
            Info = AgentInfoFactory.Create(),
        };
        LogEnrolling(logger, settings.ServerUrl!, request.Info.Hostname);

        EnrollResponse response;
        try
        {
            response = await new Contracts.V1.Enrollment.EnrollmentClient(channel)
                .EnrollAsync(request, deadline: DateTime.UtcNow.Add(CallTimeout), cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        catch (RpcException e) when (serverRejected)
        {
            throw new EnrollmentException(
                EnrollmentFailure.ServerNotTrusted,
                "The server is not trusted: it did not present the CA with the expected fingerprint, or its name does not match its certificate. The token was not sent.",
                e);
        }
        catch (RpcException e)
        {
            throw Refusal(e);
        }

        var enrolled = EnrollmentResponseValidator.Validate(response, key, fingerprint);
        store.Save(key, enrolled.CertificateDer, enrolled.CaDer);
        var pinned = AgentChannelTrust.FormatFingerprint(fingerprint);
        LogEnrolled(logger, enrolled.AgentId, pinned);
        return enrolled.AgentId;
    }

    /// <summary>
    /// The server certificate must match the address (no error other than the chain: the CA is not in the system
    /// store) and carry the CA with the expected fingerprint, which signed it.
    /// </summary>
    public static bool IsTrustedServer(X509Certificate? certificate, SslPolicyErrors errors, ReadOnlySpan<byte> fingerprint)
    {
        if (certificate is null || (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != SslPolicyErrors.None)
        {
            return false;
        }

        using var server = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        using var ca = AgentChannelTrust.FindPinnedCa(server, fingerprint);
        return ca is not null;
    }

    private static EnrollmentException Refusal(RpcException e) => e.StatusCode switch
    {
        StatusCode.PermissionDenied => new EnrollmentException(
            EnrollmentFailure.TokenRefused, "The server refused the enrollment token (unknown, expired or already used): create a new one.", e),
        StatusCode.InvalidArgument => new EnrollmentException(
            EnrollmentFailure.RequestRefused, $"The server refused the request: {e.Status.Detail}", e),
        StatusCode.ResourceExhausted => new EnrollmentException(
            EnrollmentFailure.RateLimited, "Too many enrollment attempts from this address: try again in a minute.", e),
        _ => new EnrollmentException(
            EnrollmentFailure.ServerUnavailable, $"The server could not be reached or failed ({e.StatusCode}).", e),
    };

    [LoggerMessage(Level = LogLevel.Information, Message = "Enrolling with {ServerUrl} as {Hostname}")]
    private static partial void LogEnrolling(ILogger logger, Uri serverUrl, string hostname);

    [LoggerMessage(Level = LogLevel.Information, Message = "Agent enrolled: {AgentId}, CA pinned (SHA-256 {CaFingerprint})")]
    private static partial void LogEnrolled(ILogger logger, Guid agentId, string caFingerprint);
}
