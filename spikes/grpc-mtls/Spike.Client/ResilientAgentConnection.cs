using Grpc.Core;
using Grpc.Net.Client;

namespace BackupHub.Spike.Client;

/// <summary>
/// Keeps the agent's bidirectional stream open: sends heartbeats, reads server frames and
/// reconnects with capped exponential backoff and jitter when the transport fails.
/// Authentication failures are fatal (no retry loop against a server that refuses us).
/// </summary>
public sealed class ResilientAgentConnection(GrpcChannel channel, ResilientAgentConnectionOptions options)
{
    private readonly SpikeGateway.SpikeGatewayClient _client = new(channel);
    private int _sessions;
    private int _transportFailures;
    private long _framesReceived;

    public ResilientAgentConnection(GrpcChannel channel)
        : this(channel, new ResilientAgentConnectionOptions())
    {
    }

    /// <summary>Raised for every frame received from the server.</summary>
    public event EventHandler<ServerFrame>? FrameReceived;

    /// <summary>Number of streams successfully opened (first server frame received).</summary>
    public int Sessions => Volatile.Read(ref _sessions);

    /// <summary>Number of transport failures that triggered a reconnection.</summary>
    public int TransportFailures => Volatile.Read(ref _transportFailures);

    public long FramesReceived => Interlocked.Read(ref _framesReceived);

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var attempt = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var opened = await RunSessionAsync(cancellationToken).ConfigureAwait(false);
                if (opened)
                {
                    attempt = 0;
                }
            }
            catch (RpcException ex) when (ex.StatusCode is StatusCode.Unauthenticated or StatusCode.PermissionDenied)
            {
                throw;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is RpcException or IOException or HttpRequestException or OperationCanceledException)
            {
                Interlocked.Increment(ref _transportFailures);
            }

            attempt++;
            try
            {
                await Task.Delay(Backoff(attempt), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task<bool> RunSessionAsync(CancellationToken cancellationToken)
    {
        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var call = _client.Connect(cancellationToken: sessionCts.Token);
        var opened = false;

        var heartbeat = HeartbeatAsync(call.RequestStream, sessionCts.Token);
        try
        {
            await foreach (var frame in call.ResponseStream.ReadAllAsync(sessionCts.Token).ConfigureAwait(false))
            {
                if (!opened)
                {
                    opened = true;
                    Interlocked.Increment(ref _sessions);
                }

                Interlocked.Increment(ref _framesReceived);
                FrameReceived?.Invoke(this, frame);
            }

            // Server closed the stream gracefully: treat as a transport event and reconnect.
            throw new RpcException(new Status(StatusCode.Unavailable, "Stream closed by server."));
        }
        finally
        {
            await sessionCts.CancelAsync().ConfigureAwait(false);
            try
            {
                await heartbeat.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or RpcException or IOException or InvalidOperationException)
            {
                // The heartbeat loop ends with the session; its failure is already reported by the reader.
            }
        }
    }

    private async Task HeartbeatAsync(IClientStreamWriter<AgentFrame> writer, CancellationToken cancellationToken)
    {
        long sequence = 0;
        using var timer = new PeriodicTimer(options.HeartbeatInterval);
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            await writer.WriteAsync(new AgentFrame { Sequence = ++sequence }, cancellationToken).ConfigureAwait(false);
        }
    }

    private TimeSpan Backoff(int attempt)
    {
        var exponent = Math.Min(attempt - 1, 16);
        var capped = Math.Min(options.InitialBackoff.TotalMilliseconds * Math.Pow(2, exponent), options.MaxBackoff.TotalMilliseconds);
#pragma warning disable CA5394 // Jitter does not need a cryptographic RNG.
        var jitter = Random.Shared.NextDouble() * 0.2 * capped;
#pragma warning restore CA5394
        return TimeSpan.FromMilliseconds(capped + jitter);
    }
}

public sealed record ResilientAgentConnectionOptions
{
    public TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan InitialBackoff { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromMinutes(2);
}
