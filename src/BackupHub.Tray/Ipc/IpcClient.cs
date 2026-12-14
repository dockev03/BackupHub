using BackupHub.Agent.Ipc;

namespace BackupHub.Tray.Ipc;

/// <summary>
/// The five requests of the closed contract, nothing else: there is no call here that stops, pauses or reconfigures the
/// agent, and the contract test of the agent pins the set on the other side. One short connection per request; the
/// subscription keeps its own.
/// </summary>
public sealed class IpcClient(IIpcTransport transport)
{
    public async Task<IpcStatus> GetStatusAsync(CancellationToken cancellationToken)
    {
        var response = await SendAsync(new IpcRequest(IpcProtocol.Version, IpcRequestKinds.GetStatus), cancellationToken).ConfigureAwait(false);
        return response.Status ?? throw new AgentUnreachableException("The agent answered without a status.");
    }

    /// <returns>The id of the run started.</returns>
    /// <exception cref="IpcRefusedException">FORBIDDEN, NOT_FOUND, BUSY...</exception>
    public async Task<Guid?> RunJobNowAsync(Guid jobId, CancellationToken cancellationToken)
    {
        var response = await SendAsync(new IpcRequest(IpcProtocol.Version, IpcRequestKinds.RunJobNow, jobId.ToString("D")), cancellationToken).ConfigureAwait(false);
        return response.RunId;
    }

    /// <summary>Stops the backup in progress. The agent itself keeps running.</summary>
    /// <exception cref="IpcRefusedException">FORBIDDEN, NOT_RUNNING...</exception>
    public async Task CancelRunAsync(CancellationToken cancellationToken) =>
        await SendAsync(new IpcRequest(IpcProtocol.Version, IpcRequestKinds.CancelRun), cancellationToken).ConfigureAwait(false);

    /// <returns>The folder of the logs, or null when the caller may not know it or the agent does not declare one.</returns>
    public async Task<string?> GetLogPathAsync(CancellationToken cancellationToken)
    {
        try
        {
            var response = await SendAsync(new IpcRequest(IpcProtocol.Version, IpcRequestKinds.GetLogPath), cancellationToken).ConfigureAwait(false);
            return response.LogPath;
        }
        catch (IpcRefusedException ex) when (ex.Code is IpcErrors.Forbidden or IpcErrors.NotAvailable)
        {
            return null;
        }
    }

    /// <exception cref="IpcRefusedException">TOO_MANY_SUBSCRIBERS...</exception>
    public async Task<IpcSubscription> SubscribeAsync(CancellationToken cancellationToken)
    {
        var connection = await transport.ConnectAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await connection.WriteLineAsync(IpcJson.Serialize(new IpcRequest(IpcProtocol.Version, IpcRequestKinds.SubscribeEvents)), cancellationToken).ConfigureAwait(false);
            EnsureOk(await ReadResponseAsync(connection, cancellationToken).ConfigureAwait(false));
            return new IpcSubscription(connection);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task<IpcResponse> SendAsync(IpcRequest request, CancellationToken cancellationToken)
    {
        var connection = await transport.ConnectAsync(cancellationToken).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            await connection.WriteLineAsync(IpcJson.Serialize(request), cancellationToken).ConfigureAwait(false);
            return EnsureOk(await ReadResponseAsync(connection, cancellationToken).ConfigureAwait(false));
        }
    }

    private static async Task<IpcResponse> ReadResponseAsync(IIpcConnection connection, CancellationToken cancellationToken)
    {
        var line = await connection.ReadLineAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new AgentUnreachableException("The agent closed the connection without answering.");
        return IpcJson.TryParseResponse(line) ?? throw new AgentUnreachableException("The agent sent something that is not the contract.");
    }

    private static IpcResponse EnsureOk(IpcResponse response) =>
        response.Ok ? response : throw new IpcRefusedException(response.Error ?? "UNKNOWN");
}

/// <summary>The events of the backups of this machine, until the agent or the tray closes the connection.</summary>
public sealed class IpcSubscription(IIpcConnection connection) : IAsyncDisposable
{
    /// <returns>The next event, or null when the agent closed the subscription (restart, stop).</returns>
    public async Task<IpcEvent?> ReadAsync(CancellationToken cancellationToken)
    {
        var line = await connection.ReadLineAsync(cancellationToken).ConfigureAwait(false);
        if (line is null)
        {
            return null;
        }

        var response = IpcJson.TryParseResponse(line);
        return response is { Ok: true, Event: not null }
            ? response.Event
            : throw new AgentUnreachableException("The agent sent something that is not an event.");
    }

    public ValueTask DisposeAsync() => connection.DisposeAsync();
}
