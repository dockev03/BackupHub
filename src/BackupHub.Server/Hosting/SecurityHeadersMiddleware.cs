using BackupHub.Infrastructure.Tls;

namespace BackupHub.Server.Hosting;

/// <summary>Security headers of SECURITY.md S2, on every response (API, front, static files, errors).</summary>
internal sealed class SecurityHeadersMiddleware(RequestDelegate next, TlsCertificateProvider tls)
{
    /// <summary>
    /// Scripts only from the origin, never inline. Inline style <em>attributes</em> are not needed either:
    /// React and framer-motion set styles through the CSSOM, which CSP does not restrict.
    /// </summary>
    internal const string ContentSecurityPolicy =
        "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data: blob:; font-src 'self'; " +
        "connect-src 'self'; object-src 'none'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'";

    /// <summary>One year; only sent with an operator-supplied certificate (S18).</summary>
    internal const string StrictTransportSecurity = "max-age=31536000";

    public Task InvokeAsync(HttpContext context)
    {
        var headers = context.Response.Headers;
        headers.ContentSecurityPolicy = ContentSecurityPolicy;
        headers.XContentTypeOptions = "nosniff";
        headers["Referrer-Policy"] = "no-referrer";
        headers.XFrameOptions = "DENY";
        headers["Cross-Origin-Opener-Policy"] = "same-origin";

        // API answers carry secrets shown once (TOTP enrolment, recovery codes, links, passwords): never cached unless
        // an endpoint sets its own rule afterwards (the public brand: no-cache).
        if (context.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
        {
            headers.CacheControl = "no-store";
        }

        // Never with the self-signed certificate: pinning HTTPS on a bare IP would lock the operator out
        // as soon as the certificate changes.
        if (context.Request.IsHttps && tls.IsProvided)
        {
            headers.StrictTransportSecurity = StrictTransportSecurity;
        }

        return next(context);
    }
}
