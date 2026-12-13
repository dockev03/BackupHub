using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Options;

namespace BackupHub.Infrastructure.Notifications;

/// <summary>A send that did not go through. <see cref="Permanent"/>: asking again cannot help. Never a URL nor a token.</summary>
internal sealed class NotificationSendException(string code, bool permanent, Exception? inner = null) : Exception(code, inner)
{
    public string Code { get; } = code;

    public bool Permanent { get; } = permanent;
}

/// <summary>
/// The HTTP client of the channels (S12): no redirection followed, bounded time, answer read up to a bound, no cookie,
/// and, with <see cref="NotificationsOptions.BlockPrivateNetworks"/>, no private address, checked on the address actually
/// connected to (a name that resolves again to another address cannot get round it). Built by hand rather than by the
/// HTTP client factory, whose logs would write the URLs, which may hold a token (a Telegram bot, a push monitor).
/// </summary>
internal sealed class NotificationHttp : IDisposable
{
    private readonly HttpClient _client;
    private readonly NotificationsOptions _options;

    public NotificationHttp(IOptions<NotificationsOptions> options)
    {
        _options = options.Value;
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            ConnectTimeout = _options.HttpTimeout,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectCallback = ConnectAsync,
        };
        _client = new HttpClient(handler) { Timeout = _options.HttpTimeout };
    }

    public void Dispose() => _client.Dispose();

    /// <exception cref="NotificationSendException">Refused, unreachable, too slow, or answered with an error.</exception>
    public async Task SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_options.BlockPrivateNetworks && request.RequestUri is { } uri && await ResolvesToPrivateAsync(uri.IdnHost, cancellationToken))
        {
            // Checked before sending as well: through a proxy, the connection made here is the proxy's.
            throw new NotificationSendException("private_network_blocked", permanent: true);
        }

        HttpResponseMessage response;
        try
        {
            response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (HttpRequestException exception) when (exception.InnerException is NotificationSendException blocked)
        {
            throw blocked;
        }
        catch (HttpRequestException exception)
        {
            throw new NotificationSendException("connection_failed", permanent: false, exception);
        }
        catch (TaskCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new NotificationSendException("timeout", permanent: false, exception);
        }
        catch (Exception exception) when (exception is NotSupportedException or InvalidOperationException or UriFormatException)
        {
            // A URL the client cannot use: no point in trying again.
            throw new NotificationSendException("invalid_url", permanent: true, exception);
        }

        using (response)
        {
            await DrainAsync(response, cancellationToken);
            var status = (int)response.StatusCode;
            if (status is >= 200 and < 300)
            {
                return;
            }

            var code = "http_" + status.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (status is >= 300 and < 400)
            {
                throw new NotificationSendException("redirect_refused_" + status.ToString(System.Globalization.CultureInfo.InvariantCulture), permanent: true);
            }

            throw new NotificationSendException(code, permanent: status is >= 400 and < 500 and not 408 and not 429);
        }
    }

    /// <summary>Reads the answer up to the bound and drops it: nothing of it is kept or shown.</summary>
    private async Task DrainAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var buffer = new byte[8192];
            var left = _options.MaxResponseBytes;
            while (left > 0)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, left)), cancellationToken);
                if (read == 0)
                {
                    break;
                }

                left -= read;
            }
        }
        catch (Exception exception) when (exception is IOException or HttpRequestException)
        {
            // The status is what counts; a cut answer changes nothing.
        }
    }

    private async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellationToken);
        // A proxy is the operator's choice: the target was checked before sending.
        var throughProxy = !string.Equals(context.InitialRequestMessage.RequestUri?.IdnHost, context.DnsEndPoint.Host, StringComparison.OrdinalIgnoreCase);
        if (_options.BlockPrivateNetworks && !throughProxy)
        {
            addresses = [.. addresses.Where(a => !IsPrivate(a))];
            if (addresses.Length == 0)
            {
                throw new NotificationSendException("private_network_blocked", permanent: true);
            }
        }

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static async Task<bool> ResolvesToPrivateAsync(string host, CancellationToken cancellationToken)
    {
        try
        {
            var addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host, cancellationToken);
            return addresses.Length > 0 && addresses.All(IsPrivate);
        }
        catch (SocketException)
        {
            // Unknown name: the connection will fail and say so.
            return false;
        }
    }

    /// <summary>Loopback, unspecified, RFC 1918, link-local, CGNAT (100.64/10), unique local and site-local IPv6.</summary>
    internal static bool IsPrivate(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.IPv6None))
        {
            return true;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var first = address.GetAddressBytes()[0];
            return address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || (first & 0xFE) == 0xFC;
        }

        var bytes = address.GetAddressBytes();
        return bytes[0] switch
        {
            0 or 10 or 127 => true,
            172 => bytes[1] is >= 16 and <= 31,
            192 => bytes[1] == 168,
            169 => bytes[1] == 254,
            100 => bytes[1] is >= 64 and <= 127,
            _ => false,
        };
    }
}
