using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BackupHub.Server.IntegrationTests.Infrastructure;

/// <summary>One request the fake receiver got.</summary>
public sealed record ReceivedRequest(string Method, string Path, string Query, string? Authorization, string Body)
{
    public JsonElement Json => JsonDocument.Parse(Body).RootElement;
}

/// <summary>
/// A stand-in for the services the notification channels call (webhooks, Discord, Slack, Telegram, ntfy, Uptime Kuma,
/// Healthchecks), on a loopback port: records every request, whatever its path, and answers as told.
/// </summary>
public sealed class FakeHttpReceiver : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly ConcurrentQueue<ReceivedRequest> _requests = new();

    private FakeHttpReceiver(WebApplication app, int port)
    {
        _app = app;
        BaseUrl = $"http://127.0.0.1:{port}";
    }

    /// <summary>Without a trailing slash.</summary>
    public string BaseUrl { get; }

    /// <summary>Status code and Location header of the next answers. Default: 200.</summary>
    public Func<(int Status, string? Location)> Answer { get; set; } = () => (200, null);

    public IReadOnlyList<ReceivedRequest> Requests => [.. _requests];

    public string Url(string path) => BaseUrl + path;

    public static async Task<FakeHttpReceiver> StartAsync()
    {
        var port = FreePort();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        var app = builder.Build();
        var receiver = new FakeHttpReceiver(app, port);
        app.Run(async context =>
        {
            using var reader = new StreamReader(context.Request.Body);
            var body = await reader.ReadToEndAsync(context.RequestAborted);
            receiver._requests.Enqueue(new ReceivedRequest(
                context.Request.Method,
                context.Request.Path.Value ?? string.Empty,
                context.Request.QueryString.Value ?? string.Empty,
                context.Request.Headers.Authorization.ToString() is { Length: > 0 } auth ? auth : null,
                body));
            var (status, location) = receiver.Answer();
            context.Response.StatusCode = status;
            if (location is not null)
            {
                context.Response.Headers.Location = location;
            }

            await context.Response.WriteAsync("ok", context.RequestAborted);
        });
        await app.StartAsync(TestContext.Current.CancellationToken);
        return receiver;
    }

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }
}
