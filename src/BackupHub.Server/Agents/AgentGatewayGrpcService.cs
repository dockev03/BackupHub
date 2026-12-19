using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BackupHub.Application.Agents;
using BackupHub.Application.Audit;
using BackupHub.Application.Databases;
using BackupHub.Application.Destinations;
using BackupHub.Application.Jobs;
using BackupHub.Application.Maintenance;
using BackupHub.Application.Restores;
using BackupHub.Application.Tenants;
using BackupHub.Application.Updates;
using BackupHub.Contracts;
using BackupHub.Contracts.V1;
using BackupHub.Domain.Agents;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Jobs;
using BackupHub.Domain.Restores;
using BackupHub.Domain.Updates;
using BackupHub.Infrastructure.Agents;
using BackupHub.Infrastructure.Destinations;
using BackupHub.Server.Configuration;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.Extensions.Options;
using DatabaseRestoreStatus = BackupHub.Domain.Databases.DatabaseRestoreStatus;
using DiskUsage = BackupHub.Domain.Agents.DiskUsage;

namespace BackupHub.Server.Agents;

/// <summary>
/// <c>AgentGateway.Connect</c>: the agent's main stream (PROTOCOL.md). <c>Hello</c> first, answered by
/// <c>Welcome</c>, then heartbeats and the answers to the server's requests (correlated by id, PROTOCOL.md). The agent is the one named by its certificate: no message field can designate
/// another agent or another tenant (S3, S19). One stream per agent: a newer stream closes this one, a revocation
/// ends it with <c>UNAUTHENTICATED</c>, and a stream silent for <c>OfflineAfter</c> is closed.
/// <c>AgentGateway.RenewCertificate</c>: a new certificate for a new key, within the renewal window.
/// <c>AgentGateway.GetDestinationSecrets</c>: a destination's rclone configuration, once, for the test waiting for it (S5).
/// <c>AgentGateway.GetJobSecrets</c>: what restic needs to run a job of this agent (S5).
/// <c>AgentGateway.DownloadUpdate</c>: the package of an update of this agent in progress (10b-2, S11).
/// </summary>
internal sealed partial class AgentGatewayGrpcService(
    IAgentPresence presence,
    IAgentCertificateRenewal renewal,
    IConnectedAgents connectedAgents,
    ITenantScope tenantScope,
    IAgentSecretGrants secretGrants,
    IDestinationSecrets destinationSecrets,
    IJobSecrets jobSecrets,
    IJobRuns jobRuns,
    IScheduleSync scheduleSync,
    IRunLiveEvents runEvents,
    IRepositoryStatsRequests statsRequests,
    IAuditLog audit,
    IDatabaseRestores restores,
    IFileRestores fileRestores,
    IMaintenance maintenance,
    IAgentUpdates updates,
    IOptions<AgentsOptions> options,
    IOptions<ServerOptions> server,
    TimeProvider timeProvider,
    ILogger<AgentGatewayGrpcService> logger) : AgentGateway.AgentGatewayBase
{
    internal const string ReplacedMessage = "Replaced by a newer connection of the same agent.";
    internal const string RevokedMessage = "Agent revoked.";
    internal const string SilentMessage = "No message within the offline delay.";
    private const int RunIdMaxLength = AgentCommandMapping.RunIdMaxLength;
    private const int ScheduleRevisionMaxLength = 64;

    /// <summary>Size of the chunks of <c>DownloadUpdate</c> (PROTOCOL.md: 1 MiB at most).</summary>
    internal const int UpdateChunkBytes = 1024 * 1024;

    /// <summary>When the agent ends the stream, how long a request being written has to finish (05a-2).</summary>
    private static readonly TimeSpan PumpDrainTimeout = TimeSpan.FromSeconds(5);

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

        var hello = requestStream.Current.Hello;
        await HandleHelloAsync(agentId, hello, cancellationToken);
        // The agent uses this certificate: its predecessor (renewal) or an unused successor is revoked.
        await renewal.RetireOthersAsync(agentId, Thumbprint(certificate), cancellationToken);
        // An agent back with the version of its update in progress: the update worked (10b-2).
        await updates.ObserveVersionAsync(agentId, hello.Info.AgentVersion, cancellationToken);

        using var connection = connectedAgents.Register(agentId, owner.TenantId);
        // A revocation writes the database before closing the stream: if it ran between Hello and Register, the
        // registry had nothing to close, but its status is visible now.
        if (!await presence.IsActiveAsync(agentId, cancellationToken))
        {
            throw new RpcException(new Status(StatusCode.Unauthenticated, RevokedMessage));
        }

        // Re-armed by each message: a silent stream (machine off, network lost) is closed and the agent goes offline.
        var offlineAfter = options.Value.OfflineAfter;
        using var silence = new CancellationTokenSource(offlineAfter, timeProvider);
        using var stream = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, connection.Closed, silence.Token);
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
                        ConsoleUrl = server.Value.PublicUrl?.AbsoluteUri ?? string.Empty,
                    },
                },
                stream.Token);

            // The agent's jobs, unless it already has this revision: queued, written by the pump below.
            scheduleSync.Request(owner.TenantId, agentId, hello.ScheduleRevision.Length <= ScheduleRevisionMaxLength ? hello.ScheduleRevision : null);

            // Welcome is written: from now on the pump is the only writer (gRPC allows one write at a time).
            // Two stops: no new request once the stream ends, but a write in progress is not cancelled (that aborts
            // the call: the agent would see an error for a stream it closed itself), unless the stream is gone.
            using var pumpStop = CancellationTokenSource.CreateLinkedTokenSource(stream.Token);
            using var writeAbort = CancellationTokenSource.CreateLinkedTokenSource(stream.Token);
            var pump = PumpAsync(agentId, connection.Outbox, responseStream, pumpStop.Token, writeAbort.Token);
            try
            {
                while (await requestStream.MoveNext(stream.Token))
                {
                    silence.CancelAfter(offlineAfter);
                    var message = requestStream.Current;
                    switch (message.PayloadCase)
                    {
                        case AgentMessage.PayloadOneofCase.Heartbeat:
                            if (!IsValid(message.Heartbeat))
                            {
                                throw new RpcException(new Status(StatusCode.InvalidArgument, "Invalid heartbeat."));
                            }

                            if (!await presence.HeartbeatAsync(agentId, stream.Token))
                            {
                                throw new RpcException(new Status(StatusCode.Unauthenticated, "Agent not active."));
                            }

                            if (Guid.TryParse(message.Heartbeat.RunningRunId, out var runningRunId))
                            {
                                // News of the running run, or of the restore in the run slot (06b, 07a-2): it is not lost.
                                if (!await restores.ReportRunningAsync(agentId, runningRunId, stream.Token)
                                    && !await fileRestores.ReportRunningAsync(agentId, runningRunId, stream.Token)
                                    && !await maintenance.ReportRunningAsync(agentId, runningRunId, stream.Token))
                                {
                                    await jobRuns.ReportRunningAsync(agentId, runningRunId, stream.Token);
                                }
                            }

                            break;
                        case AgentMessage.PayloadOneofCase.Response:
                            HandleResponse(agentId, connection, message.Response);
                            break;
                        case AgentMessage.PayloadOneofCase.JobEvent:
                            await HandleJobEventAsync(owner.TenantId, agentId, message.JobEvent, stream.Token);
                            break;
                        case AgentMessage.PayloadOneofCase.UpdateEvent:
                            await HandleUpdateEventAsync(agentId, message.UpdateEvent, stream.Token);
                            break;
                        default:
                            throw new RpcException(new Status(StatusCode.InvalidArgument, "Unexpected message."));
                    }
                }
            }
            finally
            {
                await pumpStop.CancelAsync();
                try
                {
                    await pump.WaitAsync(PumpDrainTimeout, timeProvider, CancellationToken.None);
                }
                catch (TimeoutException)
                {
                    // The agent no longer reads: the write is abandoned.
                    await writeAbort.CancelAsync();
                    await pump;
                }
            }
        }
        catch (OperationCanceledException) when (connection.Closed.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            if (connection.CloseReason == AgentStreamCloseReason.Revoked)
            {
                LogRevoked(logger, agentId);
                throw new RpcException(new Status(StatusCode.Unauthenticated, RevokedMessage));
            }

            LogReplaced(logger, agentId);
            throw new RpcException(new Status(StatusCode.Aborted, ReplacedMessage));
        }
        catch (OperationCanceledException) when (silence.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            LogSilent(logger, agentId, offlineAfter);
            throw new RpcException(new Status(StatusCode.Unavailable, SilentMessage));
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

    /// <summary>
    /// The secrets of a destination, for the <c>TestDestination</c> this agent is answering: granted once, while the
    /// test waits (S5). Every call is audited, granted or refused.
    /// </summary>
    public override async Task<GetDestinationSecretsResponse> GetDestinationSecrets(GetDestinationSecretsRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var (owner, _) = Authenticated(context);
        tenantScope.Enter(owner.TenantId);

        if (!Guid.TryParse(request.DestinationId, out var destinationId)
            || request.CorrelationId.Length is 0 or > AgentCommandMapping.CorrelationIdMaxLength)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Invalid destination or correlation id."));
        }

        if (!secretGrants.TryConsumeDestinationGrant(owner.AgentId, request.CorrelationId, destinationId))
        {
            LogSecretsRefused(logger, owner.AgentId, destinationId);
            await AuditSecretsAsync(owner.AgentId, destinationId, "no_pending_test");
            throw new RpcException(new Status(StatusCode.PermissionDenied, "No destination test waits for these secrets."));
        }

        RcloneRemote? remote;
        try
        {
            var secrets = await destinationSecrets.GetAsync(destinationId, context.CancellationToken);
            remote = secrets is null ? null : RcloneRemotes.For(secrets);
        }
        catch (CryptographicException)
        {
            // The Data Protection keys were lost: the configuration is unreadable.
            remote = null;
        }

        if (remote is null)
        {
            await AuditSecretsAsync(owner.AgentId, destinationId, "destination_unusable");
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "The destination cannot be used."));
        }

        await AuditSecretsAsync(owner.AgentId, destinationId, null);
        LogSecretsIssued(logger, owner.AgentId, destinationId);
        var response = new GetDestinationSecretsResponse { Remote = remote.Root };
        foreach (var (name, value) in remote.Environment)
        {
            response.RcloneEnv[name] = value;
        }

        return response;
    }

    /// <summary>
    /// The secrets of a job of the calling agent: unknown, another tenant's or another agent's job is denied alike, so
    /// an agent cannot learn which jobs exist. Not tied to a pending request: scheduled runs start on the agent alone
    /// (phase 05). Every call is audited with the run id, never with a secret.
    /// </summary>
    public override async Task<GetJobSecretsResponse> GetJobSecrets(GetJobSecretsRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var (owner, _) = Authenticated(context);
        tenantScope.Enter(owner.TenantId);

        if (!Guid.TryParse(request.JobId, out var jobId) || !Guid.TryParse(request.RunId, out var runId))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Invalid job or run id."));
        }

        var result = await jobSecrets.GetAsync(owner.AgentId, jobId, context.CancellationToken);
        await AuditJobSecretsAsync(owner.AgentId, jobId, runId, result);
        switch (result.Outcome)
        {
            case JobSecretsOutcome.Granted:
                break;
            case JobSecretsOutcome.Denied:
                LogJobSecretsRefused(logger, owner.AgentId, jobId);
                throw new RpcException(new Status(StatusCode.PermissionDenied, "No such job for this agent."));
            default:
                throw new RpcException(new Status(StatusCode.FailedPrecondition, "The job cannot run: its destination or repository is not usable."));
        }

        var secrets = result.Secrets!;
        if (await maintenance.IsOperationAsync(owner.AgentId, runId, context.CancellationToken))
        {
            // A maintenance operation (07b) uses the repository only: never the passwords of the job's database instances.
            secrets = secrets with { DatabasePasswords = new Dictionary<Guid, string>() };
        }

        LogJobSecretsIssued(logger, owner.AgentId, jobId, runId);
        var response = new GetJobSecretsResponse { ResticPassword = secrets.ResticPassword, Repository = secrets.Repository };
        foreach (var (name, value) in secrets.RcloneEnvironment)
        {
            response.RcloneEnv[name] = value;
        }

        foreach (var (instanceId, password) in secrets.DatabasePasswords ?? new Dictionary<Guid, string>())
        {
            response.DatabasePasswords[instanceId.ToString("D")] = password;
        }

        return response;
    }

    /// <summary>
    /// The secrets of a database restore (06b): granted only for a pending or running restore of the calling agent, with
    /// the repository of its job and the stored password of its target instance only. Every call is audited.
    /// </summary>
    public override async Task<GetJobSecretsResponse> GetRestoreSecrets(GetRestoreSecretsRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var (owner, _) = Authenticated(context);
        tenantScope.Enter(owner.TenantId);

        if (request.RestoreId.Length > RunIdMaxLength || !Guid.TryParse(request.RestoreId, out var restoreId))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Invalid restore id."));
        }

        // A file restore (07a-2) or a database restore (06b): the same RPC, the same answer.
        var fileResult = await fileRestores.GetSecretsAsync(owner.AgentId, restoreId, context.CancellationToken);
        var result = fileResult ?? await restores.GetSecretsAsync(owner.AgentId, restoreId, context.CancellationToken);
        var details = new Dictionary<string, string> { ["restoreId"] = restoreId.ToString(), ["kind"] = fileResult is null ? "database" : "file" };
        if (fileResult is not null && await fileRestores.GetAsync(restoreId, context.CancellationToken) is { } fileRestore)
        {
            // Audit stressed for F25: whose repository left for which agent.
            details["jobId"] = fileRestore.JobId.ToString();
            details["sourceAgentId"] = fileRestore.SourceAgentId.ToString();
            details["targetAgentId"] = fileRestore.TargetAgentId.ToString();
            details["crossAgent"] = fileRestore.CrossAgent ? "true" : "false";
        }

        if (result.Reason is { } reason)
        {
            details["reason"] = reason;
        }

        await audit.WriteAsync(
            new AuditEvent(AuditAction.RestoreSecretsIssued, result.Outcome == JobSecretsOutcome.Granted)
            {
                AgentId = owner.AgentId,
                Target = restoreId.ToString(),
                Details = details,
            },
            CancellationToken.None);
        switch (result.Outcome)
        {
            case JobSecretsOutcome.Granted:
                break;
            case JobSecretsOutcome.Denied:
                LogRestoreSecretsRefused(logger, owner.AgentId, restoreId);
                throw new RpcException(new Status(StatusCode.PermissionDenied, "No such restore waits for this agent."));
            default:
                throw new RpcException(new Status(StatusCode.FailedPrecondition, "The restore cannot run: its repository or target is not usable."));
        }

        var secrets = result.Secrets!;
        LogRestoreSecretsIssued(logger, owner.AgentId, restoreId);
        var response = new GetJobSecretsResponse { ResticPassword = secrets.ResticPassword, Repository = secrets.Repository };
        foreach (var (name, value) in secrets.RcloneEnvironment)
        {
            response.RcloneEnv[name] = value;
        }

        foreach (var (instanceId, password) in secrets.DatabasePasswords ?? new Dictionary<Guid, string>())
        {
            response.DatabasePasswords[instanceId.ToString("D")] = password;
        }

        return response;
    }

    /// <summary>
    /// The package of an update (10b-2, S11): served only to the agent named by the certificate, while its update is
    /// pending or downloading, in chunks of 1 MiB. The agent checks it itself (signature, size, SHA-256).
    /// </summary>
    public override async Task DownloadUpdate(DownloadUpdateRequest request, IServerStreamWriter<UpdateChunk> responseStream, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(responseStream);
        ArgumentNullException.ThrowIfNull(context);
        var (owner, _) = Authenticated(context);
        tenantScope.Enter(owner.TenantId);

        if (request.UpdateId.Length > RunIdMaxLength || !Guid.TryParse(request.UpdateId, out var updateId))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Invalid update id."));
        }

        var package = await updates.OpenPackageAsync(owner.AgentId, updateId, context.CancellationToken);
        if (package is null)
        {
            LogUpdateDownloadRefused(logger, owner.AgentId, updateId);
            throw new RpcException(new Status(StatusCode.PermissionDenied, "No such update waits for this agent."));
        }

        LogUpdateDownload(logger, owner.AgentId, updateId);
        await using (package)
        {
            var buffer = new byte[UpdateChunkBytes];
            while (true)
            {
                var filled = 0;
                int read;
                while (filled < buffer.Length && (read = await package.ReadAsync(buffer.AsMemory(filled), context.CancellationToken)) > 0)
                {
                    filled += read;
                }

                if (filled == 0)
                {
                    break;
                }

                await responseStream.WriteAsync(new UpdateChunk { Data = ByteString.CopyFrom(buffer, 0, filled) }, context.CancellationToken);
            }
        }
    }

    /// <summary>
    /// Writes the queued requests on the stream until it ends. A failed write ends the pump only: the transport is
    /// gone, the read loop ends with it, and the waiting requests fail when the connection is disposed.
    /// </summary>
    /// <param name="stopReading">The stream ends: no new request is taken.</param>
    /// <param name="abortWrite">The stream is gone, or the agent stopped reading: the write in progress is abandoned.</param>
    private async Task PumpAsync(
        Guid agentId,
        System.Threading.Channels.ChannelReader<OutgoingAgentRequest> outbox,
        IServerStreamWriter<ServerMessage> responseStream,
        CancellationToken stopReading,
        CancellationToken abortWrite)
    {
        try
        {
            await foreach (var outgoing in outbox.ReadAllAsync(stopReading))
            {
                await responseStream.WriteAsync(AgentCommandMapping.ToServerMessage(outgoing), abortWrite);
            }
        }
        catch (OperationCanceledException) when (stopReading.IsCancellationRequested)
        {
            // The stream ended.
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or RpcException)
        {
            LogWriteFailed(logger, agentId, exception.GetType().Name);
        }
    }

    /// <summary>
    /// Routes an answer to the request waiting for it. An unreadable answer fails that request only: the stream stays
    /// open. An answer nobody waits for (late, after its timeout) is dropped.
    /// </summary>
    private void HandleResponse(Guid agentId, IAgentRequestLink link, CommandResponse response)
    {
        var correlationId = response.CorrelationId;
        if (correlationId.Length is 0 or > AgentCommandMapping.CorrelationIdMaxLength)
        {
            LogUnmatchedResponse(logger, agentId);
            return;
        }

        var reply = AgentCommandMapping.ToReply(response);
        var matched = reply is null ? link.TryReject(correlationId) : link.TryComplete(correlationId, reply);
        if (!matched)
        {
            LogUnmatchedResponse(logger, agentId);
        }
        else if (reply is null)
        {
            LogInvalidResponse(logger, agentId);
        }
    }

    private Task AuditSecretsAsync(Guid agentId, Guid destinationId, string? refusal)
    {
        var details = new Dictionary<string, string> { ["destinationId"] = destinationId.ToString(), ["purpose"] = "test" };
        if (refusal is not null)
        {
            details["reason"] = refusal;
        }

        return audit.WriteAsync(
            new AuditEvent(AuditAction.DestinationSecretsIssued, refusal is null) { AgentId = agentId, Target = destinationId.ToString(), Details = details },
            CancellationToken.None);
    }

    private Task AuditJobSecretsAsync(Guid agentId, Guid jobId, Guid runId, JobSecretsResult result)
    {
        var details = new Dictionary<string, string> { ["jobId"] = jobId.ToString(), ["runId"] = runId.ToString() };
        if (result.Reason is { } reason)
        {
            details["reason"] = reason;
        }

        return audit.WriteAsync(
            new AuditEvent(AuditAction.JobSecretsIssued, result.Outcome == JobSecretsOutcome.Granted) { AgentId = agentId, Target = jobId.ToString(), Details = details },
            CancellationToken.None);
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

    /// <summary>
    /// Moves an update of this agent on (10b-2). The update must be one of the agent named by the certificate, in its
    /// tenant (S3, S19); a late or repeated event changes nothing. An unreadable or refused event is ignored: the stream
    /// stays open.
    /// </summary>
    private async Task HandleUpdateEventAsync(Guid agentId, UpdateEvent updateEvent, CancellationToken cancellationToken)
    {
        if (ReadUpdateEvent(updateEvent) is not { } read)
        {
            LogInvalidUpdateEvent(logger, agentId);
            return;
        }

        var outcome = await updates.RecordEventAsync(agentId, read, cancellationToken);
        if (outcome == AgentUpdateEventOutcome.Refused)
        {
            LogRefusedUpdateEvent(logger, agentId, read.UpdateId);
            return;
        }

        LogUpdateEvent(logger, agentId, read.UpdateId, read.Status, read.Reason);
    }

    internal static AgentUpdateEvent? ReadUpdateEvent(UpdateEvent updateEvent)
    {
        if (updateEvent.UpdateId.Length > RunIdMaxLength || !Guid.TryParse(updateEvent.UpdateId, out var updateId)
            || updateEvent.Version.Length > AgentUpdate.VersionMaxLength || !IsReasonCode(updateEvent.Reason))
        {
            return null;
        }

        AgentUpdateStatus? status = updateEvent.State switch
        {
            UpdateState.Downloading => AgentUpdateStatus.Downloading,
            UpdateState.Rejected => AgentUpdateStatus.Rejected,
            UpdateState.Installing => AgentUpdateStatus.Installing,
            UpdateState.Committed => AgentUpdateStatus.Succeeded,
            UpdateState.RolledBack => AgentUpdateStatus.RolledBack,
            UpdateState.Failed => AgentUpdateStatus.Failed,
            _ => null,
        };
        return status is { } known ? new AgentUpdateEvent(updateId, known, updateEvent.Version, updateEvent.Reason) : null;
    }

    /// <summary>A stable code (<c>invalid_signature</c>...): lowercase letters, digits and underscores, or empty.</summary>
    private static bool IsReasonCode(string reason) =>
        reason.Length <= AgentUpdate.ReasonMaxLength && reason.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_');

    /// <summary>
    /// Records the run from the event, idempotently (PROTOCOL.md: key <c>run_id</c> + type). The job must be one of the
    /// agent named by the certificate, in its tenant (S3, S19). An unreadable or refused event is ignored, like an
    /// unreadable answer: the stream stays open. Neither the error message nor the summary is logged; <c>PROGRESS</c>
    /// is not stored.
    /// </summary>
    private async Task HandleJobEventAsync(Guid tenantId, Guid agentId, JobEvent jobEvent, CancellationToken cancellationToken)
    {
        if (jobEvent.RunId.Length > RunIdMaxLength || !Guid.TryParse(jobEvent.RunId, out var runId)
            || jobEvent.JobId.Length > RunIdMaxLength || !Guid.TryParse(jobEvent.JobId, out var jobId)
            || jobEvent.Type == JobEventType.Unspecified || !Enum.IsDefined(jobEvent.Type)
            || jobEvent.Trigger == Contracts.V1.RunTrigger.Unspecified || !Enum.IsDefined(jobEvent.Trigger))
        {
            LogInvalidJobEvent(logger, agentId);
            return;
        }

        if (jobEvent.Trigger == Contracts.V1.RunTrigger.DatabaseRestore)
        {
            await HandleRestoreEventAsync(agentId, runId, jobId, jobEvent, cancellationToken);
            return;
        }

        if (jobEvent.Trigger == Contracts.V1.RunTrigger.FileRestore)
        {
            await HandleFileRestoreEventAsync(agentId, runId, jobId, jobEvent, cancellationToken);
            return;
        }

        if (jobEvent.Trigger is Contracts.V1.RunTrigger.IntegrityCheck or Contracts.V1.RunTrigger.RestoreTest or Contracts.V1.RunTrigger.SnapshotDeletion)
        {
            await HandleMaintenanceEventAsync(tenantId, agentId, runId, jobId, jobEvent, cancellationToken);
            return;
        }

        if (jobEvent.Type == JobEventType.Progress)
        {
            LogJobProgress(logger, agentId, jobId, runId);
            // Relayed to the browsers only for a run this agent runs (the numbers are never stored).
            if (jobEvent.Progress is { } progress && await jobRuns.IsRunningAsync(agentId, jobId, runId, cancellationToken))
            {
                runEvents.Publish(new RunLiveEvent(
                    tenantId, runId, jobId, agentId, RunLiveKind.Progress, null, timeProvider.GetUtcNow(),
                    RunLiveProgress.From(progress.PercentDone, progress.FilesDone, progress.TotalFiles, progress.BytesDone, progress.TotalBytes, progress.ErrorCount, progress.SecondsElapsed, progress.SecondsRemaining)));
            }

            return;
        }

        var recorded = await jobRuns.RecordEventAsync(agentId, ToRunEvent(runId, jobId, jobEvent), cancellationToken);
        if (recorded == RunEventOutcome.Refused)
        {
            LogRefusedJobEvent(logger, agentId, jobId, runId);
            return;
        }

        LogJobEvent(logger, agentId, jobId, runId, jobEvent.Type, recorded == RunEventOutcome.Unchanged);
        if (recorded == RunEventOutcome.Recorded)
        {
            var status = ToRunEvent(runId, jobId, jobEvent).Status;
            if (status == RunStatus.Running && jobEvent.Trigger == Contracts.V1.RunTrigger.LocalTray)
            {
                // Started from the machine, outside any server action: the log is the only trace of who asked (S7).
                await audit.WriteAsync(
                    new AuditEvent(AuditAction.LocalRunStarted, true)
                    {
                        AgentId = agentId,
                        Details = new Dictionary<string, string>
                        {
                            ["jobId"] = jobId.ToString(),
                            ["runId"] = runId.ToString(),
                            ["trigger"] = "local_tray",
                        },
                    },
                    CancellationToken.None);
            }

            runEvents.Publish(new RunLiveEvent(
                tenantId, runId, jobId, agentId,
                status == RunStatus.Running ? RunLiveKind.Started : RunLiveKind.Finished,
                status, timeProvider.GetUtcNow(), null));
            // A prune freed space: measure again now rather than at the next daily pass (F13).
            if (status == RunStatus.Succeeded && jobEvent.Summary is { Pruned: true })
            {
                statsRequests.Request(tenantId, jobId);
            }
        }
    }

    /// <summary>
    /// An event of a database restore (06b): the run id is the restore's. Recorded idempotently on the restore of this
    /// agent and job only; progress is not stored. Neither the message nor the figures are logged.
    /// </summary>
    private async Task HandleRestoreEventAsync(Guid agentId, Guid restoreId, Guid jobId, JobEvent jobEvent, CancellationToken cancellationToken)
    {
        if (jobEvent.Type == JobEventType.Progress)
        {
            return;
        }

        var status = jobEvent.Type switch
        {
            JobEventType.Started => DatabaseRestoreStatus.Running,
            JobEventType.Succeeded => DatabaseRestoreStatus.Succeeded,
            JobEventType.Failed => DatabaseRestoreStatus.Failed,
            _ => DatabaseRestoreStatus.Cancelled,
        };
        var summary = status == DatabaseRestoreStatus.Succeeded ? jobEvent.Summary : null;
        var recorded = await restores.RecordEventAsync(
            agentId,
            new DatabaseRestoreEvent(
                restoreId,
                jobId,
                status,
                jobEvent.TimestampUnixMs,
                summary?.TotalBytesProcessed,
                summary?.DurationMs,
                status is DatabaseRestoreStatus.Failed or DatabaseRestoreStatus.Succeeded ? jobEvent.ErrorMessage : null),
            cancellationToken);
        if (recorded == RunEventOutcome.Refused)
        {
            LogRefusedJobEvent(logger, agentId, jobId, restoreId);
            return;
        }

        LogRestoreEvent(logger, agentId, restoreId, jobEvent.Type, recorded == RunEventOutcome.Unchanged);
    }

    private async Task HandleFileRestoreEventAsync(Guid agentId, Guid restoreId, Guid jobId, JobEvent jobEvent, CancellationToken cancellationToken)
    {
        if (jobEvent.Type == JobEventType.Progress)
        {
            return;
        }

        var status = jobEvent.Type switch
        {
            JobEventType.Started => FileRestoreStatus.Running,
            JobEventType.Succeeded => FileRestoreStatus.Succeeded,
            JobEventType.Failed => FileRestoreStatus.Failed,
            _ => FileRestoreStatus.Cancelled,
        };
        var summary = status == FileRestoreStatus.Succeeded ? jobEvent.Summary : null;
        var recorded = await fileRestores.RecordEventAsync(
            agentId,
            new FileRestoreEvent(
                restoreId,
                jobId,
                status,
                jobEvent.TimestampUnixMs,
                jobEvent.RestoreDirectory,
                summary?.TotalFilesProcessed,
                summary?.TotalBytesProcessed,
                summary?.DurationMs,
                status is FileRestoreStatus.Failed or FileRestoreStatus.Succeeded ? jobEvent.ErrorMessage : null),
            cancellationToken);
        if (recorded == RunEventOutcome.Refused)
        {
            LogRefusedJobEvent(logger, agentId, jobId, restoreId);
            return;
        }

        LogRestoreEvent(logger, agentId, restoreId, jobEvent.Type, recorded == RunEventOutcome.Unchanged);
    }

    /// <summary>
    /// An event of a maintenance operation (07b): the run id is the operation's. Recorded idempotently on the operation of
    /// this agent and job only; progress is not stored. Neither the message nor the findings are logged.
    /// </summary>
    private async Task HandleMaintenanceEventAsync(Guid tenantId, Guid agentId, Guid operationId, Guid jobId, JobEvent jobEvent, CancellationToken cancellationToken)
    {
        if (jobEvent.Type == JobEventType.Progress)
        {
            return;
        }

        var maintenanceEvent = MaintenanceEventMapping.From(operationId, jobId, jobEvent);
        var recorded = await maintenance.RecordEventAsync(agentId, maintenanceEvent, cancellationToken);
        if (recorded == RunEventOutcome.Refused)
        {
            LogRefusedJobEvent(logger, agentId, jobId, operationId);
            return;
        }

        LogMaintenanceEvent(logger, agentId, maintenanceEvent.Kind, operationId, jobEvent.Type, recorded == RunEventOutcome.Unchanged);
        // Snapshots deleted and pruned: measure the repository again now rather than at the daily pass (F13).
        if (recorded == RunEventOutcome.Recorded && maintenanceEvent is { Kind: MaintenanceKind.SnapshotDeletion, Status: Domain.Maintenance.OperationStatus.Succeeded })
        {
            statsRequests.Request(tenantId, jobId);
        }
    }

    private static JobRunEvent ToRunEvent(Guid runId, Guid jobId, JobEvent jobEvent)
    {
        var status = jobEvent.Type switch
        {
            JobEventType.Started => RunStatus.Running,
            JobEventType.Succeeded => RunStatus.Succeeded,
            JobEventType.Failed => RunStatus.Failed,
            _ => RunStatus.Cancelled,
        };
        var trigger = jobEvent.Trigger switch
        {
            Contracts.V1.RunTrigger.Scheduled => Domain.Jobs.RunTrigger.Scheduled,
            Contracts.V1.RunTrigger.LocalTray => Domain.Jobs.RunTrigger.LocalTray,
            _ => Domain.Jobs.RunTrigger.Manual,
        };
        var summary = status == RunStatus.Succeeded && jobEvent.Summary is { } s
            ? Domain.Jobs.RunSummary.TryCreate(s.SnapshotId, s.FilesNew, s.FilesChanged, s.FilesUnmodified, s.DataAddedBytes, s.TotalBytesProcessed, s.DurationMs)
            : null;
        var message = status is RunStatus.Failed or RunStatus.Succeeded ? jobEvent.ErrorMessage : null;
        var initialized = status == RunStatus.Succeeded && jobEvent.Summary is { RepositoryInitialized: true };
        return new JobRunEvent(runId, jobId, trigger, status, jobEvent.TimestampUnixMs, summary, message, initialized);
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "Agent {AgentId} stream closed: the agent was revoked")]
    private static partial void LogRevoked(ILogger logger, Guid agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Agent {AgentId} stream closed: no message for {OfflineAfter}")]
    private static partial void LogSilent(ILogger logger, Guid agentId, TimeSpan offlineAfter);

    [LoggerMessage(Level = LogLevel.Information, Message = "Agent {AgentId} renewed its certificate")]
    private static partial void LogRenewed(ILogger logger, Guid agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Agent {AgentId} stream: writing a request failed ({ExceptionType})")]
    private static partial void LogWriteFailed(ILogger logger, Guid agentId, string exceptionType);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Agent {AgentId} answered a request nobody waits for (late or unknown)")]
    private static partial void LogUnmatchedResponse(ILogger logger, Guid agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Agent {AgentId} sent an unreadable answer: the request failed, the stream stays open")]
    private static partial void LogInvalidResponse(ILogger logger, Guid agentId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Agent {AgentId} received the secrets of destination {DestinationId} for a test")]
    private static partial void LogSecretsIssued(ILogger logger, Guid agentId, Guid destinationId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Agent {AgentId} asked for the secrets of destination {DestinationId} without a pending test: refused")]
    private static partial void LogSecretsRefused(ILogger logger, Guid agentId, Guid destinationId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Agent {AgentId} received the secrets of job {JobId} for run {RunId}")]
    private static partial void LogJobSecretsIssued(ILogger logger, Guid agentId, Guid jobId, Guid runId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Agent {AgentId} asked for the secrets of job {JobId}, which is not one of its jobs: refused")]
    private static partial void LogJobSecretsRefused(ILogger logger, Guid agentId, Guid jobId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Agent {AgentId} received the secrets of database restore {RestoreId}")]
    private static partial void LogRestoreSecretsIssued(ILogger logger, Guid agentId, Guid restoreId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Agent {AgentId} asked for the secrets of database restore {RestoreId}, which does not wait for it: refused")]
    private static partial void LogRestoreSecretsRefused(ILogger logger, Guid agentId, Guid restoreId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Agent {AgentId}: {Kind} {OperationId} {Type} (already known: {Replayed})")]
    private static partial void LogMaintenanceEvent(ILogger logger, Guid agentId, MaintenanceKind kind, Guid operationId, JobEventType type, bool replayed);

    [LoggerMessage(Level = LogLevel.Information, Message = "Agent {AgentId}: database restore {RestoreId} {Type} (already known: {Replayed})")]
    private static partial void LogRestoreEvent(ILogger logger, Guid agentId, Guid restoreId, JobEventType type, bool replayed);

    [LoggerMessage(Level = LogLevel.Information, Message = "Agent {AgentId}, job {JobId}: run {RunId} {Type} (already known: {Replayed})")]
    private static partial void LogJobEvent(ILogger logger, Guid agentId, Guid jobId, Guid runId, JobEventType type, bool replayed);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Agent {AgentId} sent an event of run {RunId} for job {JobId}, which is not one of its jobs or runs: ignored, the stream stays open")]
    private static partial void LogRefusedJobEvent(ILogger logger, Guid agentId, Guid jobId, Guid runId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Agent {AgentId}, job {JobId}: run {RunId} in progress")]
    private static partial void LogJobProgress(ILogger logger, Guid agentId, Guid jobId, Guid runId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Agent {AgentId} sent an unreadable job event: ignored, the stream stays open")]
    private static partial void LogInvalidJobEvent(ILogger logger, Guid agentId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Agent {AgentId} downloads the package of update {UpdateId}")]
    private static partial void LogUpdateDownload(ILogger logger, Guid agentId, Guid updateId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Agent {AgentId} asked for the package of update {UpdateId}, which does not wait for it: refused")]
    private static partial void LogUpdateDownloadRefused(ILogger logger, Guid agentId, Guid updateId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Agent {AgentId}, update {UpdateId}: {Status} {Reason}")]
    private static partial void LogUpdateEvent(ILogger logger, Guid agentId, Guid updateId, AgentUpdateStatus status, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Agent {AgentId} sent an event for update {UpdateId}, which is not its own: ignored")]
    private static partial void LogRefusedUpdateEvent(ILogger logger, Guid agentId, Guid updateId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Agent {AgentId} sent an unreadable update event: ignored, the stream stays open")]
    private static partial void LogInvalidUpdateEvent(ILogger logger, Guid agentId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Agent {AgentId} disconnected")]
    private static partial void LogDisconnected(ILogger logger, Guid agentId);
}
