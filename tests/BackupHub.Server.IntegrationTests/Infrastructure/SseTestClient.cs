using System.Net;
using System.Text.Json;
using System.Threading.Channels;

namespace BackupHub.Server.IntegrationTests.Infrastructure;

/// <summary>An event of a Server-Sent Events stream.</summary>
public sealed record SseEvent(string Type, string Data)
{
    public JsonElement Json => JsonDocument.Parse(Data).RootElement;
}

/// <summary>Reads <c>/api/v1/events</c> in the background; <see cref="NextAsync"/> skips the pings.</summary>
public sealed class SseTestClient : IAsyncDisposable
{
    private readonly HttpResponseMessage _response;
    private readonly Channel<SseEvent> _events = Channel.CreateUnbounded<SseEvent>();
    private readonly Task _reading;

    private SseTestClient(HttpResponseMessage response)
    {
        _response = response;
        _reading = ReadAsync();
    }

    public HttpResponseMessage Response => _response;

    /// <summary>Completes when the server ends the stream.</summary>
    public Task Ended => _reading;

    public static async Task<SseTestClient> OpenAsync(ApiClient client)
    {
        var response = await client.Http.GetAsync(new Uri("/api/v1/events", UriKind.Relative), HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var sse = new SseTestClient(response);
        // The server sends a ping first: once read, the subscription is in place.
        (await sse.NextAsync(includePings: true)).Type.Should().Be("ping");
        return sse;
    }

    public async Task<SseEvent> NextAsync(bool includePings = false, TimeSpan? timeout = null)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(timeout ?? TimeSpan.FromSeconds(10));
        while (true)
        {
            var next = await _events.Reader.ReadAsync(cts.Token);
            if (includePings || next.Type != "ping")
            {
                return next;
            }
        }
    }

    /// <summary>The agent events received within <paramref name="window"/>, pings skipped.</summary>
    public async Task<IReadOnlyList<SseEvent>> CollectAsync(TimeSpan window)
    {
        var received = new List<SseEvent>();
        using var cts = new CancellationTokenSource(window);
        try
        {
            while (true)
            {
                var next = await _events.Reader.ReadAsync(cts.Token);
                if (next.Type != "ping")
                {
                    received.Add(next);
                }
            }
        }
        catch (OperationCanceledException)
        {
            return received;
        }
        catch (ChannelClosedException)
        {
            return received;
        }
    }

    private async Task ReadAsync()
    {
        try
        {
            await using var stream = await _response.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken);
            using var reader = new StreamReader(stream);
            string? type = null;
            var data = new List<string>();
            while (await reader.ReadLineAsync(TestContext.Current.CancellationToken) is { } line)
            {
                if (line.Length == 0)
                {
                    if (type is not null || data.Count > 0)
                    {
                        await _events.Writer.WriteAsync(new SseEvent(type ?? "message", string.Join('\n', data)));
                    }

                    type = null;
                    data.Clear();
                }
                else if (line.StartsWith("event:", StringComparison.Ordinal))
                {
                    type = line[6..].Trim();
                }
                else if (line.StartsWith("data:", StringComparison.Ordinal))
                {
                    data.Add(line[5..].TrimStart());
                }
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or HttpRequestException or ObjectDisposedException)
        {
            // Stream ended by the client or the test.
        }
        finally
        {
            _events.Writer.TryComplete();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _response.Dispose();
        await _reading;
    }
}
