using System.Net;
using System.Net.Sockets;
using System.Text;

namespace BackupHub.Server.IntegrationTests.Infrastructure;

/// <summary>One message the fake server accepted.</summary>
public sealed record ReceivedMail(string From, IReadOnlyList<string> To, string Data)
{
    public string Subject => Header("Subject");

    /// <summary>The message decoded (MIME encodings undone).</summary>
    public MimeKit.MimeMessage Parse() => MimeKit.MimeMessage.Load(new MemoryStream(Encoding.ASCII.GetBytes(Data)));

    private string Header(string name)
    {
        // Headers end at the first empty line; a header may continue on lines starting with a space.
        var head = Data.Split("\r\n\r\n", 2)[0].Replace("\r\n ", " ", StringComparison.Ordinal);
        var line = head.Split("\r\n").FirstOrDefault(l => l.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase));
        return line is null ? string.Empty : line[(name.Length + 1)..].Trim();
    }
}

/// <summary>
/// A minimal SMTP server on a free local port, without encryption nor sign-in: enough for the mail alerts tests. It
/// records every accepted message and can be told to refuse the next ones (4xx: transient, 5xx: permanent).
/// </summary>
public sealed class FakeSmtpServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly List<ReceivedMail> _mails = [];
    private readonly Lock _lock = new();
    private readonly Task _loop;
    private int _refusals;
    private int _refusalCode = 451;

    public FakeSmtpServer()
    {
        _listener.Start();
        _loop = Task.Run(AcceptLoopAsync);
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public IReadOnlyList<ReceivedMail> Mails
    {
        get
        {
            lock (_lock)
            {
                return [.. _mails];
            }
        }
    }

    /// <summary>The next <paramref name="count"/> messages are refused with <paramref name="code"/> at the end of DATA.</summary>
    public void Refuse(int count, int code = 451)
    {
        lock (_lock)
        {
            _refusals = count;
            _refusalCode = code;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        try
        {
            await _loop;
        }
        catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or SocketException)
        {
            // Stopping.
        }

        _stop.Dispose();
    }

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            var client = await _listener.AcceptTcpClientAsync(_stop.Token);
            _ = Task.Run(() => ServeAsync(client));
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                await using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII);
                await using var writer = new StreamWriter(stream, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };
                await writer.WriteLineAsync("220 fake.smtp ready");
                var from = string.Empty;
                var to = new List<string>();
                while (await reader.ReadLineAsync(_stop.Token) is { } line)
                {
                    var command = line.ToUpperInvariant();
                    if (command.StartsWith("EHLO", StringComparison.Ordinal) || command.StartsWith("HELO", StringComparison.Ordinal))
                    {
                        await writer.WriteLineAsync("250-fake.smtp");
                        await writer.WriteLineAsync("250 8BITMIME");
                    }
                    else if (command.StartsWith("MAIL FROM:", StringComparison.Ordinal))
                    {
                        from = Address(line);
                        to.Clear();
                        await writer.WriteLineAsync("250 OK");
                    }
                    else if (command.StartsWith("RCPT TO:", StringComparison.Ordinal))
                    {
                        to.Add(Address(line));
                        await writer.WriteLineAsync("250 OK");
                    }
                    else if (command == "DATA")
                    {
                        await writer.WriteLineAsync("354 go ahead");
                        var data = new StringBuilder();
                        while (await reader.ReadLineAsync(_stop.Token) is { } dataLine && dataLine != ".")
                        {
                            data.Append(dataLine.StartsWith("..", StringComparison.Ordinal) ? dataLine[1..] : dataLine).Append("\r\n");
                        }

                        int refusal;
                        lock (_lock)
                        {
                            refusal = _refusals > 0 ? _refusalCode : 0;
                            if (refusal != 0)
                            {
                                _refusals--;
                            }
                            else
                            {
                                _mails.Add(new ReceivedMail(from, [.. to], data.ToString()));
                            }
                        }

                        await writer.WriteLineAsync(refusal != 0 ? $"{refusal} refused for the test" : "250 queued");
                    }
                    else if (command == "QUIT")
                    {
                        await writer.WriteLineAsync("221 bye");
                        return;
                    }
                    else
                    {
                        await writer.WriteLineAsync("250 OK");
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException)
            {
                // The client left.
            }
        }
    }

    private static string Address(string line)
    {
        var start = line.IndexOf('<', StringComparison.Ordinal);
        var end = line.IndexOf('>', StringComparison.Ordinal);
        return start >= 0 && end > start ? line[(start + 1)..end] : string.Empty;
    }
}
