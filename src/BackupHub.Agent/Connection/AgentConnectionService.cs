using BackupHub.Agent.Configuration;
using BackupHub.Agent.Hosting;
using BackupHub.Agent.Identity;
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
/// <see cref="AgentExitStatus.IdentityRefused"/>.
/// </summary>
public sealed partial class AgentConnectionService(
    IOptions<AgentOptions> options,
    AgentHelloFactory helloFactory,
    DiskUsageProbe disks,
    AgentExitStatus exitStatus,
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
                await ConnectOnceAsync(stoppingToken);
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
            }

            if (outcome == ConnectionOutcome.Fatal)
            {
                LogIdentityRefused(logger);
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

    private async Task ConnectOnceAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        using var identity = new AgentIdentityStore(settings.DataDirectory).Load()
            ?? throw new InvalidOperationException("The agent is not enrolled: run the enroll command first.");
        using var channel = AgentChannelFactory.Create(settings.ServerUrl!, identity);
        var hello = await helloFactory.CreateAsync(stoppingToken);
        LogConnecting(logger, settings.ServerUrl!);

        using var call = new AgentGateway.AgentGatewayClient(channel).Connect(cancellationToken: stoppingToken);
        await call.RequestStream.WriteAsync(new AgentMessage { Hello = hello }, stoppingToken);
        var interval = WelcomeValidator.Validate(await ReadWelcomeAsync(call.ResponseStream, stoppingToken), identity.AgentId);
        _backoff.Reset();
        LogConnected(logger, identity.AgentId, interval.TotalSeconds);

        using var streamEnded = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var reading = ReadAsync(call.ResponseStream, streamEnded.Token);
        var heartbeating = HeartbeatAsync(call.RequestStream, interval, streamEnded.Token);
        var first = await Task.WhenAny(reading, heartbeating);
        if (first == heartbeating && heartbeating.IsFaulted)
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
    private async Task ReadAsync(IAsyncStreamReader<ServerMessage> responses, CancellationToken cancellationToken)
    {
        try
        {
            while (await responses.MoveNext(cancellationToken))
            {
                // No other server message exists before phase 03.
                LogIgnored(logger, responses.Current.PayloadCase);
            }
        }
        catch (Exception e) when (cancellationToken.IsCancellationRequested
            && e is OperationCanceledException or RpcException { StatusCode: StatusCode.Cancelled })
        {
        }
    }

    private async Task HeartbeatAsync(IClientStreamWriter<AgentMessage> requests, TimeSpan interval, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(interval, timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                var heartbeat = new Heartbeat { TimestampUnixMs = timeProvider.GetUtcNow().ToUnixTimeMilliseconds() };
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

    /// <summary>The status and its detail, never a message content: nothing secret transits on this stream yet.</summary>
    private static string Describe(Exception e) => e switch
    {
        RpcException rpc => $"{rpc.StatusCode}: {rpc.Status.Detail}",
        _ => $"{e.GetType().Name}: {e.Message}",
    };

    [LoggerMessage(Level = LogLevel.Information, Message = "Connecting to {ServerUrl}")]
    private static partial void LogConnecting(ILogger logger, Uri serverUrl);

    [LoggerMessage(Level = LogLevel.Information, Message = "Agent {AgentId} connected, heartbeat every {Seconds} s")]
    private static partial void LogConnected(ILogger logger, Guid agentId, double seconds);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Heartbeat sent ({Disks} volumes)")]
    private static partial void LogHeartbeat(ILogger logger, int disks);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Server message {Payload} ignored")]
    private static partial void LogIgnored(ILogger logger, ServerMessage.PayloadOneofCase payload);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The server closed the stream")]
    private static partial void LogStreamClosed(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Connection lost or refused: {Reason}")]
    private static partial void LogStreamFailed(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Reconnecting in {Seconds:0.0} s")]
    private static partial void LogReconnecting(ILogger logger, double seconds);

    [LoggerMessage(Level = LogLevel.Critical, Message = "The server refuses the identity of this agent (revoked or unknown certificate): the agent stops. Enrol it again.")]
    private static partial void LogIdentityRefused(ILogger logger);
}
