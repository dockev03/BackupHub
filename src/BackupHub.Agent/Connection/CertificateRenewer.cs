using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BackupHub.Agent.Enrollment;
using BackupHub.Agent.Identity;
using BackupHub.Contracts.V1;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.Extensions.Logging;

namespace BackupHub.Agent.Connection;

/// <summary>The server issued an unacceptable certificate; the agent keeps its current one and tries again later.</summary>
public sealed class CertificateRenewalException(string message) : Exception(message);

/// <summary>When the agent checks its certificate against the renewal window given in <c>Welcome</c>.</summary>
public static class RenewalSchedule
{
    /// <summary>Upper bound between two checks, so that a change of clock or of window is seen.</summary>
    public static readonly TimeSpan MaxCheckInterval = TimeSpan.FromHours(1);

    /// <summary>After a failed renewal, the next attempt (the current certificate is still valid).</summary>
    public static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(5);

    /// <returns>Zero when the renewal is due (less than <paramref name="window"/> remains), else the delay before the next check.</returns>
    public static TimeSpan DelayBeforeCheck(DateTimeOffset notAfter, TimeSpan window, DateTimeOffset now)
    {
        var due = notAfter - window - now;
        return due <= TimeSpan.Zero ? TimeSpan.Zero : due < MaxCheckInterval ? due : MaxCheckInterval;
    }
}

/// <summary>
/// <c>RenewCertificate</c> (PROTOCOL.md): a new ECDSA P-256 key generated on the machine, a request without anything
/// sensitive, then the answer checked like the enrolment's (names the agent, holds the new key, client auth, signed
/// by the CA pinned at enrolment) before the new pair replaces the current one.
/// </summary>
public sealed partial class CertificateRenewer(ILogger<CertificateRenewer> logger)
{
    /// <exception cref="RpcException">Refused by the server.</exception>
    /// <exception cref="CertificateRenewalException">Unacceptable answer: nothing is stored.</exception>
    public async Task RenewAsync(ChannelBase channel, AgentIdentityStore store, AgentIdentity identity, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(identity);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var csr = new CertificateRequest("CN=agent", key, HashAlgorithmName.SHA256).CreateSigningRequest();
        var response = await new AgentGateway.AgentGatewayClient(channel).RenewCertificateAsync(
            new RenewCertificateRequest { CsrDer = ByteString.CopyFrom(csr) }, cancellationToken: cancellationToken);

        var der = response.CertificateDer.ToByteArray();
        X509Certificate2 certificate;
        try
        {
            certificate = X509CertificateLoader.LoadCertificate(der);
        }
        catch (CryptographicException)
        {
            throw new CertificateRenewalException("The renewed certificate cannot be read.");
        }

        using (certificate)
        {
            if (IssuedCertificateCheck.Problem(certificate, identity.AgentId, key, identity.Ca) is { } problem)
            {
                throw new CertificateRenewalException("The server answered with an unacceptable certificate: " + problem);
            }

            store.SaveRenewed(key, der);
            var notAfter = certificate.NotAfter.ToUniversalTime();
            LogRenewed(logger, certificate.SerialNumber, notAfter);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Certificate renewed: serial {SerialNumber}, valid until {NotAfter:O}")]
    private static partial void LogRenewed(ILogger logger, string serialNumber, DateTime notAfter);
}
