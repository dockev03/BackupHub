using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BackupHub.Application.Agents;
using BackupHub.Application.Tenants;
using BackupHub.Contracts;
using BackupHub.Contracts.V1;
using BackupHub.Domain.Agents;
using BackupHub.Infrastructure.Agents;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.Extensions.Options;
using DiskUsage = BackupHub.Domain.Agents.DiskUsage;

namespace BackupHub.Server.Agents;

/// <summary>
/// <c>AgentGateway.Connect</c>: the agent's main stream (PROTOCOL.md). <c>Hello</c> first, answered by
/// <c>Welcome</c>, then heartbeats. The agent is the one named by its certificate: no message field can designate
/// another agent or another tenant (S3, S19). One stream per agent: a newer stream closes this one.
/// <c>AgentGateway.RenewCertificate</c>: a new certificate for a new key, within the renewal window.
/// </summary>
internal sealed partial class AgentGatewayGrpcService(
    IAgentPresence presence,
    IAgentCertificateRenewal renewal,
    IConnectedAgents connectedAgents,
    ITenantScope tenantScope,
    IOptions<AgentsOptions> options,
    TimeProvider timeProvider,
    ILogger<AgentGatewayGrpcService> logger) : AgentGateway.AgentGatewayBase
{
    internal const string ReplacedMessage = "Replaced by a newer connection of the same agent.";
    private const int RunIdMaxLength = 64;

    public override async Task Connect(IAsyncStreamReader<AgentMessage> requestStream, IServerStreamWriter<ServerMessage> responseStream, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(requestStream);
        ArgumentNullException.ThrowIfNull(responseStream);
        ArgumentNullException.ThrowIfNull(context);
        var (owner, certificate) = Authenticated(context);
        var agentId = owner.AgentId;
        tenantScope.Enter(owner.TenantId);
        var cancellationToken = context.CancellationToken;

        if (!await requestStream.MoveNext(cancellationToken))
        {
            return;
        }

        if (requestStream.Current.PayloadCase != AgentMessage.PayloadOneofCase.Hello)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Hello must be the first message."));
        }

        await HandleHelloAsync(agentId, requestStream.Current.Hello, cancellationToken);
        // The agent uses this certificate: its predecessor (renewal) or an unused successor is revoked.
        await renewal.RetireOthersAsync(agentId, Thumbprint(certificate), cancellationToken);

        using var connection = connectedAgents.Register(agentId, owner.TenantId);
        using var stream = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, connection.Closed);
        LogConnected(logger, agentId);
        try
        {
            await responseStream.WriteAsync(
                new ServerMessage
                {
                    Welcome = new Welcome
                    {
                        AgentId = agentId.ToString(),
                        ProtocolVersion = AgentProtocol.Version,
                        HeartbeatIntervalSeconds = (uint)options.Value.HeartbeatInterval.TotalSeconds,
                        ServerTimeUnixMs = timeProvider.GetUtcNow().ToUnixTimeMilliseconds(),
                        CertificateRenewalWindowSeconds = (ulong)options.Value.CertificateRenewalWindow.TotalSeconds,
                    },
                },
                stream.Token);

            while (await requestStream.MoveNext(stream.Token))
            {
                var message = requestStream.Current;
                if (message.PayloadCase != AgentMessage.PayloadOneofCase.Heartbeat)
                {
                    throw new RpcException(new Status(StatusCode.InvalidArgument, "Unexpected message."));
                }

                if (!IsValid(message.Heartbeat))
                {
                    throw new RpcException(new Status(StatusCode.InvalidArgument, "Invalid heartbeat."));
                }

                if (!await presence.HeartbeatAsync(agentId, stream.Token))
                {
                    throw new RpcException(new Status(StatusCode.Unauthenticated, "Agent not active."));
                }
            }
        }
        catch (OperationCanceledException) when (connection.Closed.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            LogReplaced(logger, agentId);
            throw new RpcException(new Status(StatusCode.Aborted, ReplacedMessage));
        }
        finally
        {
            LogDisconnected(logger, agentId);
        }
    }

    public override async Task<RenewCertificateResponse> RenewCertificate(RenewCertificateRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var (owner, certificate) = Authenticated(context);
        tenantScope.Enter(owner.TenantId);

        var result = await renewal.RenewAsync(
            new CertificateRenewalRequest(owner.AgentId, Thumbprint(certificate), certificate.PublicKey.ExportSubjectPublicKeyInfo(), request.CsrDer.Memory),
            context.CancellationToken);
        switch (result.Outcome)
        {
            case CertificateRenewalOutcome.Renewed:
                LogRenewed(logger, owner.AgentId);
                return new RenewCertificateResponse { CertificateDer = ByteString.CopyFrom(result.CertificateDer) };
            case CertificateRenewalOutcome.NotDue:
                throw new RpcException(new Status(StatusCode.FailedPrecondition, "The certificate is not within its renewal window yet."));
            case CertificateRenewalOutcome.InvalidRequest:
                throw new RpcException(new Status(StatusCode.InvalidArgument, "Invalid certificate request: a valid request for a new key is required."));
            default:
                throw new RpcException(new Status(StatusCode.Unauthenticated, "Agent not active."));
        }
    }

    private static (AgentCertificateOwner Owner, X509Certificate2 Certificate) Authenticated(ServerCallContext context)
    {
        var http = context.GetHttpContext();
        var owner = AgentCertificateAuthentication.FromPrincipal(http.User);
        var certificate = http.Connection.ClientCertificate;
        return owner is null || certificate is null
            ? throw new RpcException(new Status(StatusCode.Unauthenticated, "Agent certificate required."))
            : (owner, certificate);
    }

    private static string Thumbprint(X509Certificate2 certificate) =>
        certificate.GetCertHashString(HashAlgorithmName.SHA256);

    private async Task HandleHelloAsync(Guid agentId, Hello hello, CancellationToken cancellationToken)
    {
        if (!AgentProtocol.IsCompatible(hello.ProtocolVersion))
        {
            throw new RpcException(new Status(
                StatusCode.FailedPrecondition,
                $"Protocol version {hello.ProtocolVersion} is not supported: this server speaks version {AgentProtocol.Version}."));
        }

        var info = hello.Info;
        var description = info is null
            ? null
            : AgentDescription.TryCreate(info.Hostname, info.Os, info.OsVersion, info.Arch, info.AgentVersion, info.ResticVersion, info.RcloneVersion, out _);
        if (description is null)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Invalid agent information."));
        }

        var configuration = AgentLocalConfiguration.TryCreate(hello.AllowedRoots, hello.AvailableHooks, out _)
            ?? throw new RpcException(new Status(StatusCode.InvalidArgument, "Invalid local configuration."));

        if (!await presence.HelloAsync(agentId, description, configuration, cancellationToken))
        {
            // Revoked between the authentication and now.
            throw new RpcException(new Status(StatusCode.Unauthenticated, "Agent not active."));
        }
    }

    /// <summary>Disks are validated and bounded; they are not stored in this phase.</summary>
    private static bool IsValid(Heartbeat heartbeat) =>
        heartbeat.Disks.Count <= DiskUsage.MaxPerHeartbeat
        && heartbeat.Disks.All(d => DiskUsage.TryCreate(d.MountPoint, d.TotalBytes, d.FreeBytes) is not null)
        && heartbeat.RunningRunId.Length <= RunIdMaxLength
        && (heartbeat.RunningRunId.Length == 0 || Guid.TryParse(heartbeat.RunningRunId, out _));

    [LoggerMessage(Level = LogLevel.Information, Message = "Agent {AgentId} connected")]
    private static partial void LogConnected(ILogger logger, Guid agentId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Agent {AgentId} stream replaced by a newer connection")]
    private static partial void LogReplaced(ILogger logger, Guid agentId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Agent {AgentId} renewed its certificate")]
    private static partial void LogRenewed(ILogger logger, Guid agentId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Agent {AgentId} disconnected")]
    private static partial void LogDisconnected(ILogger logger, Guid agentId);
}
