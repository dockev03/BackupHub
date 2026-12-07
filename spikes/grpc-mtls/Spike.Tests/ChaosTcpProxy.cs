using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace Spike.Tests;

/// <summary>
/// Minimal TCP relay placed between the client and Kestrel to simulate network failures:
/// <see cref="DropAll"/> resets every live connection (cable pulled, NAT reset) and
/// <see cref="Blocked"/> refuses new connections while the "network" is down.
/// </summary>
internal sealed class ChaosTcpProxy : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly IPEndPoint _target;
    private readonly ConcurrentDictionary<Guid, (TcpClient Client, TcpClient Upstream)> _links = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;

    public ChaosTcpProxy(IPEndPoint target)
    {
        _target = target;
        _listener.Start();
        _acceptLoop = AcceptLoopAsync(_cts.Token);
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public volatile bool Blocked;

    public int ActiveConnections => _links.Count;

    public void DropAll()
    {
        foreach (var (id, link) in _links)
        {
            Close(link.Client);
            Close(link.Upstream);
            _links.TryRemove(id, out _);
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                return;
            }

            if (Blocked)
            {
                Close(client);
                continue;
            }

            var upstream = new TcpClient();
            try
            {
                await upstream.ConnectAsync(_target, ct).ConfigureAwait(false);
            }
            catch (SocketException)
            {
                Close(client);
                upstream.Dispose();
                continue;
            }

            var id = Guid.NewGuid();
            _links[id] = (client, upstream);
            _ = PumpAsync(id, client, upstream, ct);
        }
    }

    private async Task PumpAsync(Guid id, TcpClient client, TcpClient upstream, CancellationToken ct)
    {
        try
        {
            await Task.WhenAny(
                client.GetStream().CopyToAsync(upstream.GetStream(), ct),
                upstream.GetStream().CopyToAsync(client.GetStream(), ct)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException)
        {
            // Connection torn down by DropAll or by a peer.
        }
        finally
        {
            Close(client);
            Close(upstream);
            _links.TryRemove(id, out _);
        }
    }

    private static void Close(TcpClient client)
    {
        try
        {
            // Linger 0 sends an RST, like a real network reset.
            if (client.Client is { } socket)
            {
                socket.LingerState = new LingerOption(true, 0);
            }
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
        }

        client.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        _listener.Stop();
        DropAll();
        try
        {
            await _acceptLoop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        _listener.Dispose();
        _cts.Dispose();
    }
}
