using System.Text;

namespace BackupHub.Agent.Ipc;

/// <summary>Reads UTF-8 lines from a stream, refusing a line longer than a limit instead of buffering it.</summary>
internal sealed class BoundedLineReader(Stream stream, int maxBytes)
{
    private readonly byte[] _buffer = new byte[4096];
    private readonly List<byte> _line = [];
    private int _start;
    private int _end;

    /// <returns>The next line without its end of line; null at the end of the stream.</returns>
    /// <exception cref="InvalidDataException">The line is longer than the limit.</exception>
    public async Task<string?> ReadLineAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            if (_start == _end)
            {
                _start = 0;
                _end = await stream.ReadAsync(_buffer, cancellationToken);
                if (_end == 0)
                {
                    return null;
                }
            }

            var span = _buffer.AsSpan(_start, _end - _start);
            var newline = span.IndexOf((byte)'\n');
            var take = newline < 0 ? span.Length : newline;
            if (_line.Count + take > maxBytes)
            {
                throw new InvalidDataException("Message too long.");
            }

            _line.AddRange(span[..take].ToArray());
            _start += take + (newline < 0 ? 0 : 1);
            if (newline >= 0)
            {
                var text = Encoding.UTF8.GetString([.. _line]).TrimEnd('\r');
                _line.Clear();
                return text;
            }
        }
    }
}
