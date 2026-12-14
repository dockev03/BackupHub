using System.Threading.Channels;
using BackupHub.Agent.Ipc;
using BackupHub.Tray.Ipc;

namespace BackupHub.Tray.Tests;

/// <summary>An agent in memory: answers the requests of the contract through the transport seam, like the service would.</summary>
internal sealed class FakeAgent : IIpcTransport
{
    private readonly Lock _gate = new();
    private readonly List<Channel<string>> _subscribers = [];

    public bool Up { get; set; } = true;

    public IpcStatus Status { get; set; } = TestData.Status();

    public string? LogPath { get; set; }

    public string? Refusal { get; set; }

    public List<IpcRequest> Requests { get; } = [];

    public int StatusReads => Requests.Count(r => r.Type == IpcRequestKinds.GetStatus);

    public ValueTask<IIpcConnection> ConnectAsync(CancellationToken cancellationToken) =>
        Up ? ValueTask.FromResult<IIpcConnection>(new Connection(this)) : throw new AgentUnreachableException("down");

    public void Publish(IpcEvent ipcEvent)
    {
        var line = IpcJson.Serialize(new IpcResponse { Ok = true, Event = ipcEvent });
        lock (_gate)
        {
            _subscribers.ForEach(s => s.Writer.TryWrite(line));
        }
    }

    /// <summary>The agent restarts or stops: every subscription ends.</summary>
    public void DropSubscribers()
    {
        lock (_gate)
        {
            _subscribers.ForEach(s => s.Writer.TryComplete());
            _subscribers.Clear();
        }
    }

    private sealed class Connection(FakeAgent agent) : IIpcConnection
    {
        private readonly Channel<string> _inbound = Channel.CreateUnbounded<string>();

        public async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken) =>
            await _inbound.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false) ? await _inbound.Reader.ReadAsync(cancellationToken).ConfigureAwait(false) : null;

        public ValueTask WriteLineAsync(string line, CancellationToken cancellationToken)
        {
            var request = IpcJson.TryParseRequest(line)!;
            lock (agent._gate)
            {
                agent.Requests.Add(request);
            }

            if (agent.Refusal is { } refusal && request.Type != IpcRequestKinds.GetStatus)
            {
                _inbound.Writer.TryWrite(IpcJson.Serialize(IpcResponse.Failure(refusal)));
                return ValueTask.CompletedTask;
            }

            switch (request.Type)
            {
                case IpcRequestKinds.GetStatus:
                    _inbound.Writer.TryWrite(IpcJson.Serialize(new IpcResponse { Ok = true, Status = agent.Status }));
                    break;
                case IpcRequestKinds.GetLogPath:
                    _inbound.Writer.TryWrite(IpcJson.Serialize(agent.LogPath is null ? IpcResponse.Failure(IpcErrors.NotAvailable) : new IpcResponse { Ok = true, LogPath = agent.LogPath }));
                    break;
                case IpcRequestKinds.RunJobNow:
                    _inbound.Writer.TryWrite(IpcJson.Serialize(new IpcResponse { Ok = true, RunId = Guid.NewGuid() }));
                    break;
                case IpcRequestKinds.CancelRun:
                    _inbound.Writer.TryWrite(IpcJson.Serialize(new IpcResponse { Ok = true }));
                    break;
                case IpcRequestKinds.SubscribeEvents:
                    _inbound.Writer.TryWrite(IpcJson.Serialize(new IpcResponse { Ok = true }));
                    var forwarder = Channel.CreateUnbounded<string>();
                    lock (agent._gate)
                    {
                        agent._subscribers.Add(forwarder);
                    }

                    _ = Task.Run(async () =>
                    {
                        await foreach (var item in forwarder.Reader.ReadAllAsync())
                        {
                            _inbound.Writer.TryWrite(item);
                        }

                        _inbound.Writer.TryComplete();
                    }, CancellationToken.None);
                    break;
                default:
                    _inbound.Writer.TryWrite(IpcJson.Serialize(IpcResponse.Failure(IpcErrors.UnknownRequest)));
                    break;
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            _inbound.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }
}

internal static class Wait
{
    public static async Task UntilAsync(Func<bool> condition, string what, int seconds = 10)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Timed out waiting for " + what);
            }

            await Task.Delay(10);
        }
    }
}
