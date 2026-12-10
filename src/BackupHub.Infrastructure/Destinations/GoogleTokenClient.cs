using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using BackupHub.Domain.Destinations;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BackupHub.Infrastructure.Destinations;

internal enum TokenExchangeOutcome
{
    Succeeded,
    Failed,
    NoRefreshToken,
}

internal sealed record TokenExchangeResult(TokenExchangeOutcome Outcome, RcloneToken? Token = null);

/// <summary>
/// Exchanges the authorisation code for a token at Google's token endpoint. No redirect is followed, the response is
/// bounded and the request has its own timeout. Neither the code, the secret nor the tokens reach the logs.
/// </summary>
internal sealed partial class GoogleTokenClient(
    HttpClient http,
    IOptions<GoogleOAuthOptions> options,
    TimeProvider timeProvider,
    ILogger<GoogleTokenClient> logger)
{
    public const string HttpClientName = "google-oauth";

    /// <summary>A token response is a few hundred bytes.</summary>
    public const long MaxResponseBytes = 64 * 1024;

    public async Task<TokenExchangeResult> ExchangeCodeAsync(
        string clientId,
        string clientSecret,
        string code,
        Uri redirectUri,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(options.Value.TokenRequestTimeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, options.Value.TokenEndpoint)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["code"] = code,
                    ["client_id"] = clientId,
                    ["client_secret"] = clientSecret,
                    ["redirect_uri"] = redirectUri.AbsoluteUri,
                    ["grant_type"] = "authorization_code",
                }),
            };
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                LogRefused((int)response.StatusCode);
                return new TokenExchangeResult(TokenExchangeOutcome.Failed);
            }

            var body = await response.Content.ReadFromJsonAsync<GoogleTokenResponse>(timeout.Token);
            return ToResult(body);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException or InvalidOperationException)
        {
            // OperationCanceledException from the caller is not swallowed: only our own timeout is a failed exchange.
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            LogFailed(ex.GetType().Name);
            return new TokenExchangeResult(TokenExchangeOutcome.Failed);
        }
    }

    private TokenExchangeResult ToResult(GoogleTokenResponse? body)
    {
        if (body is null || string.IsNullOrWhiteSpace(body.AccessToken))
        {
            return new TokenExchangeResult(TokenExchangeOutcome.Failed);
        }

        if (string.IsNullOrWhiteSpace(body.RefreshToken))
        {
            return new TokenExchangeResult(TokenExchangeOutcome.NoRefreshToken);
        }

        var lifetime = body.ExpiresIn is > 0 and <= 86_400 ? body.ExpiresIn.Value : 3600;
        var token = new RcloneToken(
            body.AccessToken.Trim(),
            RcloneToken.DefaultTokenType,
            body.RefreshToken.Trim(),
            timeProvider.GetUtcNow().AddSeconds(lifetime));
        return new TokenExchangeResult(TokenExchangeOutcome.Succeeded, token);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Google refused the authorisation code exchange (HTTP {Status}).")]
    private partial void LogRefused(int status);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The authorisation code exchange with Google failed ({Error}).")]
    private partial void LogFailed(string error);

    private sealed record GoogleTokenResponse(
        [property: JsonPropertyName("access_token")] string? AccessToken,
        [property: JsonPropertyName("refresh_token")] string? RefreshToken,
        [property: JsonPropertyName("expires_in")] int? ExpiresIn);
}
