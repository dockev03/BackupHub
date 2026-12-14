namespace BackupHub.Tray.Ipc;

/// <summary>
/// Where the line protocol of the agent travels. Windows uses a named pipe (<see cref="NamedPipeTransport"/>); macOS will
/// bring a Unix socket (phase 11) without touching anything above this seam.
/// </summary>
public interface IIpcTransport
{
    /// <exception cref="AgentUnreachableException">The agent does not listen (service stopped, wrong name, refused).</exception>
    ValueTask<IIpcConnection> ConnectAsync(CancellationToken cancellationToken);
}

/// <summary>One connection: lines in, lines out. Closing it ends the conversation.</summary>
public interface IIpcConnection : IAsyncDisposable
{
    /// <returns>The next line without its terminator, or null when the agent closed the connection.</returns>
    ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken);

    ValueTask WriteLineAsync(string line, CancellationToken cancellationToken);
}

/// <summary>The agent cannot be reached, or the conversation broke off. The tray shows "service stopped" and retries.</summary>
public sealed class AgentUnreachableException : Exception
{
    public AgentUnreachableException()
    {
    }

    public AgentUnreachableException(string message)
        : base(message)
    {
    }

    public AgentUnreachableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>The agent answered with an error code of the contract (<c>FORBIDDEN</c>, <c>BUSY</c>...).</summary>
public sealed class IpcRefusedException : Exception
{
    public IpcRefusedException()
        : this("UNKNOWN")
    {
    }

    public IpcRefusedException(string code)
        : base("The agent refused the request: " + code) => Code = code;

    public IpcRefusedException(string code, Exception innerException)
        : base("The agent refused the request: " + code, innerException) => Code = code;

    public string Code { get; }
}
