using BackupHub.Server.Branding;
using Microsoft.AspNetCore.StaticFiles;

namespace BackupHub.Server.Hosting;

/// <summary>Serves the built front (wwwroot) with an SPA fallback that never swallows API or health routes.</summary>
internal static class SpaHosting
{
    public static WebApplication UseSpaStaticFiles(this WebApplication app)
    {
        app.UseDefaultFiles();
        app.UseStaticFiles(new StaticFileOptions
        {
            ContentTypeProvider = new FileExtensionContentTypeProvider(),
            OnPrepareResponse = context => ApplyFileHeaders(context.Context, context.File.Name),
        });
        return app;
    }

    public static WebApplication MapSpaFallback(this WebApplication app)
    {
        // Unknown API or health routes are real 404s, not the front's index.html.
        // The front itself is public (the sign-in page is part of it): data only comes through the API.
        app.Map("/api/{**rest}", () => Results.Problem(statusCode: StatusCodes.Status404NotFound)).AllowAnonymous();
        app.Map("/health/{**rest}", () => Results.NotFound()).AllowAnonymous();
        app.MapFallbackToFile("{*path:nonfile}", "index.html", new StaticFileOptions
        {
            OnPrepareResponse = context => ApplyFileHeaders(context.Context, context.File.Name),
        }).AllowAnonymous();
        return app;
    }

    private static void ApplyFileHeaders(HttpContext context, string fileName)
    {
        var headers = context.Response.Headers;
        if (context.Request.Path.StartsWithSegments("/assets", StringComparison.Ordinal))
        {
            // Vite fingerprints everything under /assets: safe to cache forever.
            headers.CacheControl = "public, max-age=31536000, immutable";
        }
        else
        {
            headers.CacheControl = "no-cache";
        }

        if (fileName.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
        {
            // S13: an SVG opened directly can never run a script.
            headers.ContentSecurityPolicy = BrandingEndpoints.SvgContentSecurityPolicy;
        }
    }
}
