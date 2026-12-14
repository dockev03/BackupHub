using System.Text;
using BackupHub.Agent.Ipc;

namespace BackupHub.Tray.Ipc;

/// <summary>
/// One JSON object per line over a stream. A line longer than the contract's maximum is a broken agent, not data to
/// buffer: the conversation is cut.
/// </summary>
internal sealed class LineConnection(Stream stream, int maxLineBytes = IpcProtocol.MaxResponseBytes) : IIpcConnection
{
    private readonly byte[] _buffer = new byte[4096];
    private int _start;
    private int _end;

    public async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
    {
        using var line = new MemoryStream();
        while (true)
        {
            if (_start == _end)
            {
                _start = 0;
                _end = await ReadAsync(cancellationToken).ConfigureAwait(false);
                if (_end == 0)
                {
                    // The agent closed the connection: a half line is not a message.
                    return null;
                }
            }

            var newline = Array.IndexOf(_buffer, (byte)'\n', _start, _end - _start);
            var take = (newline < 0 ? _end : newline) - _start;
            if (line.Length + take > maxLineBytes)
            {
                throw new AgentUnreachableException("The agent sent a line longer than the contract allows.");
            }

            line.Write(_buffer, _start, take);
            _start += take;
            if (newline >= 0)
            {
                _start++;
                return Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length).TrimEnd('\r');
            }
        }
    }

    public async ValueTask WriteLineAsync(string line, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        try
        {
            await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            throw new AgentUnreachableException("The agent closed the connection.", ex);
        }
    }

    public ValueTask DisposeAsync() => stream.DisposeAsync();

    private async Task<int> ReadAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await stream.ReadAsync(_buffer, cancellationToken).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            throw new AgentUnreachableException("The agent closed the connection.", ex);
        }
    }
}
