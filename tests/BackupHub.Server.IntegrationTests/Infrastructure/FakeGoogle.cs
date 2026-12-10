using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BackupHub.Server.IntegrationTests.Infrastructure;

/// <summary>A stand-in for Google's token endpoint on a loopback port: records the code exchanges and answers as told.</summary>
public sealed class FakeGoogle : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly ConcurrentQueue<IReadOnlyDictionary<string, string>> _requests = new();

    private FakeGoogle(WebApplication app, int port)
    {
        _app = app;
        TokenEndpoint = $"http://127.0.0.1:{port}/token";
        AuthorizationEndpoint = $"http://127.0.0.1:{port}/auth";
    }

    public string TokenEndpoint { get; }

    public string AuthorizationEndpoint { get; }

    /// <summary>Status code, body and delay of the next answers. Default: a full token.</summary>
    public Func<(int Status, string Body, TimeSpan Delay, string? Location)> Answer { get; set; } = () => (200, Token(), TimeSpan.Zero, null);

    /// <summary>The form fields of each exchange received, in order.</summary>
    public IReadOnlyList<IReadOnlyDictionary<string, string>> Requests => [.. _requests];

    public static string Token(string accessToken = "fake-access", string? refreshToken = "fake-refresh", int expiresIn = 3599) =>
        refreshToken is null
            ? $$"""{"access_token":"{{accessToken}}","expires_in":{{expiresIn}},"token_type":"Bearer"}"""
            : $$"""{"access_token":"{{accessToken}}","expires_in":{{expiresIn}},"refresh_token":"{{refreshToken}}","token_type":"Bearer","scope":"https://www.googleapis.com/auth/drive.file"}""";

    public static async Task<FakeGoogle> StartAsync()
    {
        var port = FreePort();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        var app = builder.Build();
        var google = new FakeGoogle(app, port);
        app.MapPost("/token", async (HttpContext context) =>
        {
            var form = await context.Request.ReadFormAsync(TestContext.Current.CancellationToken);
            google._requests.Enqueue(form.ToDictionary(f => f.Key, f => f.Value.ToString(), StringComparer.Ordinal));
            var (status, body, delay, location) = google.Answer();
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, context.RequestAborted);
            }

            context.Response.StatusCode = status;
            if (location is not null)
            {
                context.Response.Headers.Location = location;
            }

            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(body, context.RequestAborted);
        });
        await app.StartAsync(TestContext.Current.CancellationToken);
        return google;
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
