using System.Globalization;
using System.Security.Claims;
using BackupHub.Application.Audit;
using BackupHub.Application.Branding;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Branding;
using BackupHub.Infrastructure.Branding;
using BackupHub.Server.Auth;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace BackupHub.Server.Branding;

/// <summary>
/// White-label brand (W01): the public brand and its images, and the administration API.
/// Images are only ever served from what the active brand references (no directory access), with the S13 headers.
/// </summary>
internal static class BrandingEndpoints
{
    /// <summary>Same value as for any SVG served by the front: no script, no network, whatever opens the file.</summary>
    internal const string SvgContentSecurityPolicy = "sandbox; default-src 'none'; style-src 'unsafe-inline'";

    public static IEndpointRouteBuilder MapBrandingEndpoints(this IEndpointRouteBuilder endpoints)
    {
        // Public: the sign-in page needs it. It holds nothing private (BrandDocument).
        endpoints.MapGet("/api/v1/branding", GetBrandAsync).AllowAnonymous();
        endpoints.MapGet("/branding/{**name}", GetAssetAsync).AllowAnonymous();

        var admin = endpoints.MapGroup("/api/v1/admin/branding").RequireAuthorization(AuthSetup.AdminPolicy);
        admin.MapGet(string.Empty, GetStateAsync);
        admin.MapPut(string.Empty, UpdateAsync);
        admin.MapPut("/assets/{slot}", UploadAssetAsync);
        admin.MapDelete("/assets/{slot}", RemoveAssetAsync);
        admin.MapPost("/reset", ResetAsync);
        return endpoints;
    }

    private static async Task<IResult> GetBrandAsync(HttpContext context, IBrandProvider provider, CancellationToken cancellationToken)
    {
        var snapshot = await provider.GetAsync(cancellationToken);
        var etag = $"\"{snapshot.Brand.Version}\"";
        context.Response.Headers.CacheControl = "no-cache";
        context.Response.Headers.ETag = etag;
        if (context.Request.Headers.IfNoneMatch.Contains(etag))
        {
            return Results.StatusCode(StatusCodes.Status304NotModified);
        }

        return Results.Ok(snapshot.Brand);
    }

    private static async Task<IResult> GetAssetAsync(string? name, HttpContext context, IBrandProvider provider, CancellationToken cancellationToken)
    {
        var snapshot = await provider.GetAsync(cancellationToken);
        // Exact match on the names the active brand references: nothing else is reachable, whatever the path.
        if (name is null || !snapshot.Assets.TryGetValue(name, out var asset))
        {
            return Results.NotFound();
        }

        var headers = context.Response.Headers;
        headers.CacheControl = "no-cache";
        headers.ETag = asset.ETag;
        headers.XContentTypeOptions = "nosniff";
        if (asset.ContentType == "image/svg+xml")
        {
            // S13: whatever opens this file directly, no script can run.
            headers.ContentSecurityPolicy = SvgContentSecurityPolicy;
        }

        if (context.Request.Headers.IfNoneMatch.Contains(asset.ETag))
        {
            return Results.StatusCode(StatusCodes.Status304NotModified);
        }

        return Results.Bytes(asset.Data, asset.ContentType);
    }

    private static async Task<IResult> GetStateAsync(IBrandAdmin admin, CancellationToken cancellationToken) =>
        Results.Ok(await admin.GetStateAsync(cancellationToken));

    private static async Task<IResult> UpdateAsync(
        Dictionary<string, string?>? body,
        HttpContext context,
        IBrandAdmin admin,
        IAuditLog audit,
        CancellationToken cancellationToken)
    {
        if (body is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "A JSON object is required.");
        }

        var result = await admin.UpdateAsync(body, cancellationToken);
        if (!result.Succeeded)
        {
            return Results.ValidationProblem(result.Errors.ToDictionary(e => e.Key, e => new[] { e.Value }, StringComparer.Ordinal));
        }

        await audit.WriteAsync(new AuditEvent(AuditAction.BrandUpdated, true)
        {
            UserId = UserId(context),
            Details = new Dictionary<string, string> { ["fields"] = string.Join(',', result.State!.Overrides.Keys.Order(StringComparer.Ordinal)) },
        }, cancellationToken);
        return Results.Ok(result.State);
    }

    private static async Task<IResult> UploadAssetAsync(
        string slot,
        HttpContext context,
        IBrandAdmin admin,
        IAuditLog audit,
        IOptions<BrandingOptions> options,
        CancellationToken cancellationToken)
    {
        if (!BrandAssetSlots.TryParse(slot, out var parsed))
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Unknown image slot.");
        }

        var max = options.Value.MaxAssetBytes;
        var tooLarge = Results.Problem(statusCode: StatusCodes.Status413PayloadTooLarge, title: $"The file is too large (maximum {max.ToString(CultureInfo.InvariantCulture)} bytes).");
        if (context.Request.ContentLength > max)
        {
            await RejectedAsync(audit, context, parsed, "size", cancellationToken);
            return tooLarge;
        }

        // The body is the file itself. Read one byte past the limit: a chunked upload cannot hide its size.
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await context.Request.Body.ReadAsync(chunk, cancellationToken)) > 0)
        {
            buffer.Write(chunk, 0, read);
            if (buffer.Length > max)
            {
                await RejectedAsync(audit, context, parsed, "size", cancellationToken);
                return tooLarge;
            }
        }

        var data = buffer.ToArray();
        var result = await admin.SetAssetAsync(parsed, data, cancellationToken);
        if (!result.Succeeded)
        {
            await RejectedAsync(audit, context, parsed, "type", cancellationToken);
            return Results.Problem(statusCode: StatusCodes.Status415UnsupportedMediaType, title: result.Error);
        }

        await audit.WriteAsync(new AuditEvent(AuditAction.BrandAssetUploaded, true)
        {
            UserId = UserId(context),
            Details = new Dictionary<string, string>
            {
                ["slot"] = parsed.Name(),
                ["type"] = result.State!.Brand.Logos.For(parsed).Split('.')[^1],
                ["size"] = data.Length.ToString(CultureInfo.InvariantCulture),
            },
        }, cancellationToken);
        return Results.Ok(result.State);
    }

    private static async Task<IResult> RemoveAssetAsync(string slot, HttpContext context, IBrandAdmin admin, IAuditLog audit, CancellationToken cancellationToken)
    {
        if (!BrandAssetSlots.TryParse(slot, out var parsed))
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Unknown image slot.");
        }

        var state = await admin.RemoveAssetAsync(parsed, cancellationToken);
        await audit.WriteAsync(new AuditEvent(AuditAction.BrandAssetRemoved, true)
        {
            UserId = UserId(context),
            Details = new Dictionary<string, string> { ["slot"] = parsed.Name() },
        }, cancellationToken);
        return Results.Ok(state);
    }

    private static async Task<IResult> ResetAsync(HttpContext context, IBrandAdmin admin, IAuditLog audit, CancellationToken cancellationToken)
    {
        var state = await admin.ResetAsync(cancellationToken);
        await audit.WriteAsync(new AuditEvent(AuditAction.BrandReset, true) { UserId = UserId(context) }, cancellationToken);
        return Results.Ok(state);
    }

    private static Task RejectedAsync(IAuditLog audit, HttpContext context, BrandAssetSlot slot, string reason, CancellationToken cancellationToken) =>
        audit.WriteAsync(new AuditEvent(AuditAction.BrandAssetRejected, false)
        {
            UserId = UserId(context),
            Details = new Dictionary<string, string> { ["slot"] = slot.Name(), ["reason"] = reason },
        }, cancellationToken);

    private static Guid? UserId(HttpContext context) =>
        Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;
}
