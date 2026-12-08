using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text.Json;
using BackupHub.Application.Agents;
using BackupHub.Application.Tenants;
using BackupHub.Server.Auth;
using BackupHub.Server.Configuration;
using Microsoft.Extensions.Options;

namespace BackupHub.Server.Events;

/// <summary>
/// <c>GET /api/v1/events</c>: Server-Sent Events for the browser (ADR-0015). Only the events of the session's tenant
/// are sent (S19). The stream ends after <see cref="UiOptions.EventsStreamLifetime"/> so that the browser reopens it
/// and the session is checked again.
/// </summary>
internal static class ServerEventsEndpoints
{
    public const string AgentEventType = "agent";
    public const string PingEventType = "ping";

    /// <summary>Keeps proxies and the browser from closing an idle stream.</summary>
    internal static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(15);

    public static IEndpointRouteBuilder MapServerEventsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/events", Open).RequireAuthorization(AuthSetup.ReaderPolicy);
        return endpoints;
    }

    private static IResult Open(
        HttpContext context,
        ITenantContext tenant,
        IAgentEvents events,
        ServerEventsLimiter limiter,
        IOptions<UiOptions> ui,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (!tenant.IsResolved || !Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
        {
            return Results.Unauthorized();
        }

        var lease = limiter.TryAcquire(userId, ui.Value.EventsStreamsPerUser);
        if (lease is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status429TooManyRequests, title: "Too many open event streams.");
        }

        context.Response.RegisterForDispose(lease);
        var subscription = events.Subscribe(tenant.TenantId);
        context.Response.RegisterForDispose(subscription);
        context.Response.Headers.CacheControl = "no-store";
        // Asks nginx-like proxies not to buffer the stream.
        context.Response.Headers["X-Accel-Buffering"] = "no";
        return TypedResults.ServerSentEvents(Produce(subscription, ui.Value.EventsStreamLifetime, timeProvider, cancellationToken));
    }

    private static async IAsyncEnumerable<SseItem<string>> Produce(
        IAgentEventSubscription subscription,
        TimeSpan lifetime,
        TimeProvider timeProvider,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var expiry = new CancellationTokenSource(lifetime, timeProvider);
        using var stream = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, expiry.Token);
        var reader = subscription.Reader;
        // Sent first so the browser knows the stream is open (and proxies flush their headers).
        yield return new SseItem<string>(string.Empty, PingEventType);

        Task<bool>? waiting = null;
        while (true)
        {
            bool readable;
            try
            {
                waiting ??= reader.WaitToReadAsync(stream.Token).AsTask();
                using var pingDelay = CancellationTokenSource.CreateLinkedTokenSource(stream.Token);
                var ping = Task.Delay(PingInterval, timeProvider, pingDelay.Token);
                var first = await Task.WhenAny(waiting, ping);
                if (first == ping)
                {
                    await ping;
                    readable = false;
                }
                else
                {
                    // The pending delay would otherwise keep a timer until it fires.
                    await pingDelay.CancelAsync();
                    readable = await waiting;
                    waiting = null;
                    if (!readable)
                    {
                        yield break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                yield break;
            }

            if (!readable)
            {
                yield return new SseItem<string>(string.Empty, PingEventType);
                continue;
            }

            while (reader.TryRead(out var presenceEvent))
            {
                yield return new SseItem<string>(Serialize(presenceEvent), AgentEventType);
            }
        }
    }

    /// <summary>The tenant is not sent: the browser only sees its own.</summary>
    private static string Serialize(AgentPresenceEvent presenceEvent) =>
        JsonSerializer.Serialize(
            new AgentEventData(presenceEvent.AgentId, StateName(presenceEvent.State), presenceEvent.At),
            JsonSerializerOptions.Web);

    private static string StateName(AgentPresenceState state) => state switch
    {
        AgentPresenceState.Online => "online",
        AgentPresenceState.Offline => "offline",
        _ => "revoked",
    };

    private sealed record AgentEventData(Guid AgentId, string State, DateTimeOffset At);
}
