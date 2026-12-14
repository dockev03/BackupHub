using System.IO.Pipes;
using System.Security.Principal;

namespace BackupHub.Tray.Ipc;

/// <summary>
/// The named pipe of the Windows service (<c>docs/WINDOWS-CLIENT.md</c>). The client offers its identity for
/// identification only: the service reads the token to decide who may start a backup, it never acts as the user.
/// </summary>
public sealed class NamedPipeTransport(string pipeName, TimeSpan? connectTimeout = null) : IIpcTransport
{
    private static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(2);

    public async ValueTask<IIpcConnection> ConnectAsync(CancellationToken cancellationToken)
    {
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        try
        {
            await pipe.ConnectAsync((int)(connectTimeout ?? DefaultConnectTimeout).TotalMilliseconds, cancellationToken).ConfigureAwait(false);
            return new LineConnection(pipe);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw new AgentUnreachableException("The agent does not listen on its pipe.", ex);
        }
        catch
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
