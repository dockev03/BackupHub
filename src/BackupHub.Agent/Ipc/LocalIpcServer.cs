using System.IO.Pipes;
using System.Text;
using BackupHub.Agent.Jobs;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BackupHub.Agent.Ipc;

/// <summary>
/// The agent's end of the local pipe (docs/WINDOWS-CLIENT.md): one JSON object per line, requests answered one by one,
/// <c>SubscribeEvents</c> turning the connection into a stream of events. Bounded everywhere: connections, request size,
/// idle time, slow readers. A client that misbehaves is disconnected; the agent and its backups never depend on one.
/// </summary>
public sealed partial class LocalIpcServer(
    IPipeServerFactory pipes,
    ICallerIdentityResolver resolver,
    IpcRequestHandler handler,
    IpcStatusProvider status,
    ILogger<LocalIpcServer> logger)
    : BackgroundService
{
    /// <summary>Connections served at once, the one waiting for the next client included.</summary>
    public const int MaxConnections = 16;

    public static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(60);

    public static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var slots = new SemaphoreSlim(MaxConnections);
        var serving = new List<Task>();
        NamedPipeServerStream? listening = null;
        try
        {
            listening = await CreateListeningAsync(slots, stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await listening.WaitForConnectionAsync(stoppingToken);
                }
                catch (IOException)
                {
                    // A client that left before being served: listen again on a fresh instance.
                    await listening.DisposeAsync();
                    slots.Release();
                    listening = await CreateListeningAsync(slots, stoppingToken);
                    continue;
                }

                // The next instance exists before this client is served: the name is never left without one, and a client
                // that connects while this one is being torn down is not lost.
                var connected = listening;
                try
                {
                    listening = await CreateListeningAsync(slots, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    await connected.DisposeAsync();
                    listening = null;
                    throw;
                }

                serving.RemoveAll(t => t.IsCompleted);
                serving.Add(ServeAsync(connected, slots, stoppingToken));
            }
        }
        catch (OperationCanceledException)
        {
            // The agent is stopping.
        }
        finally
        {
            if (listening is not null)
            {
                await listening.DisposeAsync();
            }
        }

        await Task.WhenAll(serving);
    }

    /// <summary>An instance waiting for a client, once a place is free; tries again when the pipe cannot be created.</summary>
    private async Task<NamedPipeServerStream> CreateListeningAsync(SemaphoreSlim slots, CancellationToken stoppingToken)
    {
        while (true)
        {
            await slots.WaitAsync(stoppingToken);
            try
            {
                return pipes.Create();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                slots.Release();
                LogCannotListen(logger, e);
                await Task.Delay(RetryDelay, stoppingToken);
            }
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, SemaphoreSlim slots, CancellationToken stoppingToken)
    {
        try
        {
            await using (pipe)
            {
                await ServeConnectionAsync(pipe, stoppingToken);
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or InvalidDataException)
        {
            // A client that left, a message that was too long, or the agent stopping: nothing else depends on it.
        }
        finally
        {
            slots.Release();
        }
    }

    private async Task ServeConnectionAsync(NamedPipeServerStream pipe, CancellationToken stoppingToken)
    {
        CallerIdentity? caller = null;
        var reader = new BoundedLineReader(pipe, IpcProtocol.MaxRequestBytes);
        while (true)
        {
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            idle.CancelAfter(IdleTimeout);
            string? line;
            try
            {
                line = await reader.ReadLineAsync(idle.Token);
            }
            catch (InvalidDataException)
            {
                await WriteAsync(pipe, IpcResponse.Failure(IpcErrors.InvalidRequest), stoppingToken);
                return;
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
                return;
            }

            if (line is null)
            {
                return;
            }

            // Windows lets a server read the token of the client only once the client has written: so after the first line.
            caller ??= ResolveCaller(pipe);
            if (caller is null)
            {
                return;
            }

            if (IpcJson.TryParseRequest(line) is not { } request)
            {
                await WriteAsync(pipe, IpcResponse.Failure(IpcErrors.InvalidRequest), stoppingToken);
                return;
            }

            if (request.Type == IpcRequestKinds.SubscribeEvents)
            {
                await SubscribeAsync(pipe, request, caller, stoppingToken);
                return;
            }

            await WriteAsync(pipe, handler.Handle(request, caller), stoppingToken);
        }
    }

    private CallerIdentity? ResolveCaller(NamedPipeServerStream pipe)
    {
        try
        {
            return resolver.Resolve(pipe);
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            LogCallerUnknown(logger, e);
            return null;
        }
    }

    private async Task SubscribeAsync(NamedPipeServerStream pipe, IpcRequest request, CallerIdentity caller, CancellationToken stoppingToken)
    {
        if (handler.Check(request, caller) is { } refused)
        {
            await WriteAsync(pipe, refused, stoppingToken);
            return;
        }

        using var subscription = status.TrySubscribe();
        if (subscription is null)
        {
            await WriteAsync(pipe, IpcResponse.Failure(IpcErrors.TooManySubscribers), stoppingToken);
            return;
        }

        await WriteAsync(pipe, new IpcResponse { Ok = true }, stoppingToken);

        // The client sends nothing more: a read that ends means it left, and frees the slot.
        using var left = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var watcher = Task.Run(
            async () =>
            {
                var buffer = new byte[256];
                try
                {
                    while (await pipe.ReadAsync(buffer, left.Token) > 0)
                    {
                    }
                }
                catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException)
                {
                }

                await left.CancelAsync();
            },
            CancellationToken.None);
        try
        {
            await foreach (var ipcEvent in subscription.Events.ReadAllAsync(left.Token))
            {
                await WriteAsync(pipe, new IpcResponse { Ok = true, Event = ipcEvent }, left.Token);
            }
        }
        finally
        {
            await left.CancelAsync();
            await watcher;
        }
    }

    private static async Task WriteAsync(NamedPipeServerStream pipe, IpcResponse response, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(IpcJson.Serialize(response) + "\n");
        if (bytes.Length > IpcProtocol.MaxResponseBytes)
        {
            bytes = Encoding.UTF8.GetBytes(IpcJson.Serialize(IpcResponse.Failure(IpcErrors.NotAvailable)) + "\n");
        }

        // A client that does not read must not hold the connection (or the agent's shutdown) for ever.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(WriteTimeout);
        await pipe.WriteAsync(bytes, timeout.Token);
        await pipe.FlushAsync(timeout.Token);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The local pipe could not be opened; trying again")]
    private static partial void LogCannotListen(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A local client was refused: its identity could not be read")]
    private static partial void LogCallerUnknown(ILogger logger, Exception exception);
}
