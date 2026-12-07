using Microsoft.AspNetCore.Antiforgery;

namespace BackupHub.Server.Auth;

/// <summary>
/// CSRF protection of every state-changing API request, sign-in included (S1). The front reads the token from the
/// <c>XSRF-TOKEN</c> cookie (<c>GET /api/v1/auth/antiforgery</c>) and sends it in the <c>X-XSRF-TOKEN</c> header.
/// </summary>
internal sealed class AntiforgeryValidationMiddleware(RequestDelegate next, IAntiforgery antiforgery)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var request = context.Request;
        if (request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase) && IsStateChanging(request.Method))
        {
            try
            {
                await antiforgery.ValidateRequestAsync(context);
            }
            catch (AntiforgeryValidationException)
            {
                await Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "Invalid or missing anti-forgery token.",
                    type: "antiforgery").ExecuteAsync(context);
                return;
            }
        }

        await next(context);
    }

    private static bool IsStateChanging(string method) =>
        !(HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method) || HttpMethods.IsTrace(method));
}
