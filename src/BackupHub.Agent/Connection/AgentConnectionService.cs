using BackupHub.Agent.Browsing;
using BackupHub.Agent.Configuration;
using BackupHub.Agent.Destinations;
using BackupHub.Agent.Hosting;
using BackupHub.Agent.Identity;
using BackupHub.Agent.Jobs;
using BackupHub.Contracts.V1;
using Grpc.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BackupHub.Agent.Connection;

/// <summary>
/// Keeps the <c>Connect</c> stream open (PROTOCOL.md, "Flux principal Connect"): <c>Hello</c>, <c>Welcome</c>, then a
/// heartbeat at the interval the server asked for. When the stream ends the agent reconnects after an exponential
/// backoff with jitter (<see cref="ReconnectBackoff"/>); a refused identity (<c>UNAUTHENTICATED</c>) stops it with
/// <see cref="AgentExitStatus.IdentityRefused"/>. Once the certificate is within the renewal window given in
/// <c>Welcome</c>, the agent renews it (<see cref="CertificateRenewer"/>) and reopens the stream with the new one.
/// Requests of the server (<c>ListDirectory</c>, <c>TestDestination</c>, <c>RunJobNow</c>, <c>CancelRun</c>) are answered by
/// <see cref="CommandDispatcher"/>, alongside heartbeats (with the run in progress) and the <c>JobEvent</c> messages of
/// <see cref="JobEventOutbox"/>; one write at a time goes to the stream.
/// </summary>
public sealed partial class AgentConnectionService(
    IOptions<AgentOptions> options,
    AgentHelloFactory helloFactory,
    DiskUsageProbe disks,
    CertificateRenewer renewer,
    CommandDispatcher commands,
    RunCoordinator runs,
    JobEventOutbox jobEvents,
    CurrentJobSecretsClient currentJobSecrets,
    JobSecretCache jobSecretCache,
    ILogger<CachingJobSecretsClient> cachingLogger,
    Updates.UpdateManager updates,
    Updates.UpdateEventOutbox updateEvents,
    AgentExitStatus exitStatus,
    ConsoleAddress consoleAddress,
    IHostApplicationLifetime lifetime,
    TimeProvider timeProvider,
    ILogger<AgentConnectionService> logger) : BackgroundService
{
    /// <summary>The server must answer <c>Hello</c> within this delay.</summary>
    public static readonly TimeSpan WelcomeTimeout = TimeSpan.FromSeconds(30);

    /// <summary>After a failed heartbeat write, how long the status of the call is awaited.</summary>
    private static readonly TimeSpan StatusGracePeriod = TimeSpan.FromSeconds(5);

    private readonly ReconnectBackoff _backoff = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            ConnectionOutcome outcome;
            try
            {
                var renewed = await ConnectOnceAsync(stoppingToken);
                // A write that succeeded may not have reached the server: unless the agent is stopping, the latest
                // events go again on the next stream (the server records them idempotently).
                if (!stoppingToken.IsCancellationRequested)
                {
                    jobEvents.RequeueRecent();
                }

                if (renewed)
                {
                    // The certificate was renewed: reconnect at once with the new one.
                    LogReconnectingWithRenewedCertificate(logger);
                    continue;
                }

                LogStreamClosed(logger);
                outcome = ConnectionOutcome.Retry;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (RpcException e) when (stoppingToken.IsCancellationRequested && e.StatusCode == StatusCode.Cancelled)
            {
                return;
            }
#pragma warning disable CA1031 // Whatever ends the stream, the loop decides between reconnecting and stopping.
            catch (Exception e)
#pragma warning restore CA1031
            {
                outcome = ConnectionFailurePolicy.Classify(e);
                LogStreamFailed(logger, Describe(e));
                if (!stoppingToken.IsCancellationRequested)
                {
                    jobEvents.RequeueRecent();
                }
            }

            if (outcome == ConnectionOutcome.Fatal)
            {
                LogIdentityRefused(logger);
                // A revoked agent keeps no secret for offline runs (ADR-0005).
                jobSecretCache.Clear();
                exitStatus.ExitCode = AgentExitStatus.IdentityRefused;
                lifetime.StopApplication();
                return;
            }

            var delay = outcome == ConnectionOutcome.RetryAtMaximum ? _backoff.NextMaximumDelay() : _backoff.NextDelay();
            LogReconnecting(logger, delay.TotalSeconds);
            try
            {
                await Task.Delay(delay, timeProvider, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <returns>True when the stream was closed to use a renewed certificate.</returns>
    private async Task<bool> ConnectOnceAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        var store = new AgentIdentityStore(settings.DataDirectory);
        using var identity = store.Load()
            ?? throw new InvalidOperationException("The agent is not enrolled: run the enroll command first.");
        using var channel = AgentChannelFactory.Create(settings.ServerUrl!, identity);
        var hello = await helloFactory.CreateAsync(stoppingToken);
        LogConnecting(logger, settings.ServerUrl!);

        using var call = new AgentGateway.AgentGatewayClient(channel).Connect(cancellationToken: stoppingToken);
        await call.RequestStream.WriteAsync(new AgentMessage { Hello = hello }, stoppingToken);
        var terms = WelcomeValidator.Validate(await ReadWelcomeAsync(call.ResponseStream, stoppingToken), identity.AgentId);
        _backoff.Reset();
        consoleAddress.Received(terms.ConsoleUrl);
        if (terms.ConsoleUrlIgnored)
        {
            LogConsoleUrlIgnored(logger);
        }

        LogConnected(logger, identity.AgentId, terms.HeartbeatInterval.TotalSeconds);
        // The server accepted this version: an update that brought it is kept (10b-2).
        updates.OnConnected();

        using var streamEnded = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        using var writer = new SerializedStreamWriter(call.RequestStream);
        var streamJobSecrets = new GrpcJobSecretsClient(channel);
        var channelClients = new ChannelClients(
            new GrpcDestinationSecretsClient(channel),
            new CachingJobSecretsClient(streamJobSecrets, jobSecretCache, cachingLogger),
            new GrpcRestoreSecretsClient(channel),
            new Updates.GrpcUpdatePackageSource(channel));
        // The scheduler wraps it in the cache itself.
        using var scheduledSecrets = currentJobSecrets.Attach(streamJobSecrets);
        var reading = ReadAsync(call.ResponseStream, writer, channelClients, streamEnded.Token);
        var heartbeating = HeartbeatAsync(writer, terms.HeartbeatInterval, streamEnded.Token);
        var publishing = jobEvents.PumpAsync(writer.WriteAsync, streamEnded.Token);
        var reportingUpdates = updateEvents.PumpAsync(writer.WriteAsync, streamEnded.Token);
        var renewing = RenewWhenDueAsync(channel, store, identity, terms.RenewalWindow, streamEnded.Token);
        var first = await Task.WhenAny(reading, heartbeating, publishing, reportingUpdates, renewing);
        if ((first == heartbeating || first == publishing || first == reportingUpdates) && first.IsFaulted)
        {
            // A failed write says little: the status of the call (ABORTED, UNAUTHENTICATED...) is in the response stream.
            await Task.WhenAny(reading, Task.Delay(StatusGracePeriod, timeProvider, stoppingToken));
        }

        var readingEnded = reading.IsCompleted;
        await streamEnded.CancelAsync();
        if (readingEnded)
        {
            await reading;
        }

        await heartbeating;
        await publishing;
        await reportingUpdates;
        return await renewing;
    }

    /// <summary>Waits until the certificate is within the window, then renews it; retries while it stays valid.</summary>
    /// <returns>True once renewed; false when the stream ended first.</returns>
    private async Task<bool> RenewWhenDueAsync(Grpc.Net.Client.GrpcChannel channel, AgentIdentityStore store, AgentIdentity identity, TimeSpan? window, CancellationToken cancellationToken)
    {
        try
        {
            if (window is not { } renewalWindow)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, timeProvider, cancellationToken);
                return false;
            }

            var notAfter = new DateTimeOffset(identity.Certificate.NotAfter.ToUniversalTime());
            while (true)
            {
                var delay = RenewalSchedule.DelayBeforeCheck(notAfter, renewalWindow, timeProvider.GetUtcNow());
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, timeProvider, cancellationToken);
                    continue;
                }

                try
                {
                    LogRenewing(logger, notAfter);
                    await renewer.RenewAsync(channel, store, identity, cancellationToken);
                    return true;
                }
                catch (Exception e) when (!cancellationToken.IsCancellationRequested
                    && e is RpcException or CertificateRenewalException or IOException or UnauthorizedAccessException)
                {
                    // The current certificate stays valid: keep the stream and try again later.
                    LogRenewalFailed(logger, Describe(e), RenewalSchedule.RetryDelay.TotalMinutes);
                    await Task.Delay(RenewalSchedule.RetryDelay, timeProvider, cancellationToken);
                }
            }
        }
        catch (Exception e) when (cancellationToken.IsCancellationRequested
            && e is OperationCanceledException or RpcException { StatusCode: StatusCode.Cancelled })
        {
            return false;
        }
    }

    private static async Task<ServerMessage> ReadWelcomeAsync(IAsyncStreamReader<ServerMessage> responses, CancellationToken stoppingToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        timeout.CancelAfter(WelcomeTimeout);
        try
        {
            return await responses.MoveNext(timeout.Token)
                ? responses.Current
                : throw new AgentProtocolException("The server closed the stream without answering Hello.");
        }
        catch (Exception e) when (!stoppingToken.IsCancellationRequested && timeout.IsCancellationRequested
            && e is OperationCanceledException or RpcException { StatusCode: StatusCode.Cancelled })
        {
            throw new TimeoutException($"No Welcome within {WelcomeTimeout.TotalSeconds} s.", e);
        }
    }

    /// <summary>Returns when the server ends the stream normally; throws its status otherwise.</summary>
    private async Task ReadAsync(IAsyncStreamReader<ServerMessage> responses, SerializedStreamWriter writer, ChannelClients secrets, CancellationToken cancellationToken)
    {
        var inFlight = new List<Task>();
        try
        {
            while (await responses.MoveNext(cancellationToken))
            {
                // Answered aside: a long listing never holds back the next message.
                inFlight.RemoveAll(task => task.IsCompleted);
                inFlight.Add(AnswerAsync(responses.Current, writer, secrets, cancellationToken));
            }
        }
        catch (Exception e) when (cancellationToken.IsCancellationRequested
            && e is OperationCanceledException or RpcException { StatusCode: StatusCode.Cancelled })
        {
        }
        finally
        {
            await Task.WhenAll(inFlight);
        }
    }

    private async Task AnswerAsync(ServerMessage message, SerializedStreamWriter writer, ChannelClients secrets, CancellationToken cancellationToken)
    {
        try
        {
            var response = await commands.HandleAsync(message, secrets.Destinations, secrets.Jobs, secrets.Restores, secrets.Packages, cancellationToken);
            if (response is null)
            {
                LogIgnored(logger, message.PayloadCase);
                return;
            }

            await writer.WriteAsync(new AgentMessage { Response = response }, cancellationToken);
        }
        catch (Exception e) when (e is OperationCanceledException or RpcException or InvalidOperationException or IOException)
        {
            // The stream is closing: the reading loop reports why.
            LogAnswerNotSent(logger, message.PayloadCase);
        }
    }

    private async Task HeartbeatAsync(SerializedStreamWriter requests, TimeSpan interval, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(interval, timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                var heartbeat = new Heartbeat
                {
                    TimestampUnixMs = timeProvider.GetUtcNow().ToUnixTimeMilliseconds(),
                    RunningRunId = runs.RunningRunId?.ToString("D") ?? string.Empty,
                };
                heartbeat.Disks.AddRange(disks.Measure());
                await requests.WriteAsync(new AgentMessage { Heartbeat = heartbeat }, cancellationToken);
                LogHeartbeat(logger, heartbeat.Disks.Count);
            }
        }
        catch (Exception e) when (cancellationToken.IsCancellationRequested
            && e is OperationCanceledException or RpcException { StatusCode: StatusCode.Cancelled })
        {
        }
    }

    /// <summary>The secrets services on the channel of the current stream: a run keeps the one it started with.</summary>
    private sealed record ChannelClients(IDestinationSecretsClient Destinations, IJobSecretsClient Jobs, IRestoreSecretsClient Restores, Updates.IUpdatePackageSource Packages);

    /// <summary>The status and its detail, never a message content (no key or certificate is ever logged).</summary>
    private static string Describe(Exception e) => e switch
    {
        RpcException rpc => $"{rpc.StatusCode}: {rpc.Status.Detail}",
        _ => $"{e.GetType().Name}: {e.Message}",
    };

    [LoggerMessage(Level = LogLevel.Warning, Message = "The server gave a console address the tray client may not open (not an http(s) address without credentials); the tray will not offer it.")]
    private static partial void LogConsoleUrlIgnored(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Connecting to {ServerUrl}")]
    private static partial void LogConnecting(ILogger logger, Uri serverUrl);

    [LoggerMessage(Level = LogLevel.Information, Message = "Agent {AgentId} connected, heartbeat every {Seconds} s")]
    private static partial void LogConnected(ILogger logger, Guid agentId, double seconds);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Heartbeat sent ({Disks} volumes)")]
    private static partial void LogHeartbeat(ILogger logger, int disks);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Server message {Payload} ignored")]
    private static partial void LogIgnored(ILogger logger, ServerMessage.PayloadOneofCase payload);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Answer to {Payload} not sent: the stream is closing")]
    private static partial void LogAnswerNotSent(ILogger logger, ServerMessage.PayloadOneofCase payload);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The server closed the stream")]
    private static partial void LogStreamClosed(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Connection lost or refused: {Reason}")]
    private static partial void LogStreamFailed(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Certificate valid until {NotAfter:O} is within the renewal window: renewing")]
    private static partial void LogRenewing(ILogger logger, DateTimeOffset notAfter);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Certificate renewal failed: {Reason}. Next attempt in {Minutes} min")]
    private static partial void LogRenewalFailed(ILogger logger, string reason, double minutes);

    [LoggerMessage(Level = LogLevel.Information, Message = "Reconnecting with the renewed certificate")]
    private static partial void LogReconnectingWithRenewedCertificate(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Reconnecting in {Seconds:0.0} s")]
    private static partial void LogReconnecting(ILogger logger, double seconds);

    [LoggerMessage(Level = LogLevel.Critical, Message = "The server refuses the identity of this agent (revoked or unknown certificate): the agent stops. Enrol it again.")]
    private static partial void LogIdentityRefused(ILogger logger);
}
