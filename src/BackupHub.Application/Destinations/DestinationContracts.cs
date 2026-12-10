using BackupHub.Domain.Destinations;

namespace BackupHub.Application.Destinations;

/// <summary>What an API may show of a destination: never the client secret nor a token.</summary>
/// <param name="ClientId">The Google OAuth client id: public by nature, shown to recognise the client.</param>
/// <param name="Scope">The OAuth scope the destination was created with.</param>
/// <param name="TokenExpiresAt">Expiry of the stored access token (rclone renews it with the refresh token), or null without a token.</param>
public sealed record DestinationDto(
    Guid Id,
    string Name,
    DestinationType Type,
    string RootFolder,
    DestinationStatus Status,
    string ClientId,
    string Scope,
    bool HasToken,
    DateTimeOffset? TokenExpiresAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public enum DestinationOutcome
{
    Done,
    NotFound,

    /// <summary>Another destination of the tenant already has this name (compared without case).</summary>
    DuplicateName,

    /// <summary>A backup job uses the destination: it cannot be deleted.</summary>
    InUse,

    /// <summary>A repository lives in the destination: it cannot be deleted, nor its folder changed (decision 04b).</summary>
    HasRepositories,
}

public sealed record DestinationResult(DestinationOutcome Outcome, DestinationDto? Destination = null)
{
    public static DestinationResult Of(DestinationOutcome outcome) => new(outcome);
}

/// <summary>The OAuth client and token of a destination, as stored (encrypted) and, later, handed to rclone.</summary>
/// <param name="TokenJson">The token as rclone reads it, or null until the destination is authorised.</param>
public sealed record DestinationConfig(string ClientId, string ClientSecret, string Scope, string? TokenJson)
{
    /// <summary>Never shows the secret nor the token: this type ends up in exceptions and logs by accident.</summary>
    public sealed override string ToString() => "DestinationConfig { *** }";
}

/// <summary>Destinations of the tenant in scope (S19). Names and folder are validated by the caller with the <c>Destination.TryNormalize</c> methods.</summary>
public interface IDestinations
{
    /// <summary>By name.</summary>
    Task<IReadOnlyList<DestinationDto>> ListAsync(CancellationToken cancellationToken);

    Task<DestinationDto?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Creates a <c>Pending</c> destination holding the OAuth client.</summary>
    Task<DestinationResult> CreateAsync(string name, string? rootFolder, string clientId, string clientSecret, Guid userId, CancellationToken cancellationToken);

    Task<DestinationResult> UpdateAsync(Guid id, string name, string? rootFolder, Guid userId, CancellationToken cancellationToken);

    Task<DestinationOutcome> DeleteAsync(Guid id, Guid userId, CancellationToken cancellationToken);

    /// <summary>Stores a token pasted from <c>rclone authorize</c> and connects the destination.</summary>
    Task<DestinationResult> SetTokenAsync(Guid id, RcloneToken token, Guid userId, CancellationToken cancellationToken);
}

/// <summary>Can the integrated OAuth flow be used with the public URL of this instance?</summary>
/// <param name="Reason">Null when available; <c>public_url_missing</c>, <c>not_https</c> or <c>host_is_ip</c>.</param>
/// <param name="RedirectUri">The URI to register in the Google OAuth client, or null when the public URL is unusable.</param>
public sealed record OAuthAvailability(bool Available, string? Reason, Uri? RedirectUri, string Scope);

public enum OAuthStartOutcome
{
    Started,
    NotFound,
}

public sealed record OAuthStartResult(OAuthStartOutcome Outcome, string? AuthorizationUrl = null);

/// <summary>What the callback concluded. <see cref="Code"/> is <c>ok</c> or a stable error code, never text from Google.</summary>
public sealed record OAuthCompletion(string Code, Guid? DestinationId)
{
    public const string Ok = "ok";
    public const string StateInvalid = "state_invalid";
    public const string Denied = "denied";
    public const string ExchangeFailed = "exchange_failed";
    public const string NoRefreshToken = "no_refresh_token";

    public bool Succeeded => Code == Ok;
}

/// <summary>The integrated Google OAuth flow (ADR-0016).</summary>
public interface IDestinationOAuth
{
    /// <summary>Starts an authorisation of an existing destination; the administrator's browser is sent to the returned URL.</summary>
    Task<OAuthStartResult> StartAsync(Guid destinationId, Uri redirectUri, Guid userId, CancellationToken cancellationToken);

    /// <summary>
    /// Ends an authorisation from the callback. Anonymous: the <paramref name="state"/> alone says who started it, for
    /// which tenant and destination; the scope enters that tenant only once the state is valid.
    /// </summary>
    Task<OAuthCompletion> CompleteAsync(string? state, string? code, string? errorCode, Uri redirectUri, CancellationToken cancellationToken);
}

/// <summary>What a tool run needs of a destination, decrypted. Never returned by an API nor logged.</summary>
public sealed record DestinationSecrets(Guid Id, DestinationType Type, string RootFolder, DestinationStatus Status, DestinationConfig Config)
{
    public sealed override string ToString() => $"DestinationSecrets {{ Id = {Id}, *** }}";
}

/// <summary>
/// Reads the decrypted configuration of a destination of the tenant in scope (S19). Used only to hand it to an agent
/// at run time (S5): through <c>GetDestinationSecrets</c> or, later, <c>GetJobSecrets</c>.
/// </summary>
public interface IDestinationSecrets
{
    /// <returns>Null when the destination does not exist in the tenant.</returns>
    Task<DestinationSecrets?> GetAsync(Guid destinationId, CancellationToken cancellationToken);
}
