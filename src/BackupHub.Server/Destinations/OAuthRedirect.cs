using System.Net;
using BackupHub.Application.Destinations;

namespace BackupHub.Server.Destinations;

/// <summary>
/// Decides whether Google can redirect back to this instance. Google refuses a redirect URI that is plain HTTP (except
/// for <c>localhost</c>) or an IP address: those instances use the pasted token instead.
/// </summary>
internal static class OAuthRedirect
{
    public const string CallbackPath = "/api/v1/destinations/oauth/callback";

    public static OAuthAvailability Evaluate(Uri? publicUrl, string scope)
    {
        if (publicUrl is null)
        {
            return Unavailable("public_url_missing", scope);
        }

        var isLocalhost = string.Equals(publicUrl.Host, "localhost", StringComparison.OrdinalIgnoreCase);
        if (publicUrl.Scheme != Uri.UriSchemeHttps && !(publicUrl.Scheme == Uri.UriSchemeHttp && isLocalhost))
        {
            return Unavailable("not_https", scope);
        }

        if (!isLocalhost && IPAddress.TryParse(publicUrl.Host.Trim('[', ']'), out _))
        {
            return Unavailable("host_is_ip", scope);
        }

        // GetLeftPart drops a default port: Google compares the redirect URI with the registered one as text.
        var redirect = new Uri(publicUrl.GetLeftPart(UriPartial.Authority) + publicUrl.AbsolutePath.TrimEnd('/') + CallbackPath);
        return new OAuthAvailability(true, null, redirect, scope);
    }

    private static OAuthAvailability Unavailable(string reason, string scope) => new(false, reason, null, scope);
}
