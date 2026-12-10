using System.Globalization;
using BackupHub.Application.Audit;
using BackupHub.Application.Destinations;
using BackupHub.Application.Tenants;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Destinations;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace BackupHub.Infrastructure.Destinations;

/// <summary>The integrated Google OAuth flow. The callback is anonymous, authenticated by the signed <c>state</c> alone (ADR-0016).</summary>
internal sealed class DestinationOAuth(
    BackupHubDbContext db,
    ITenantContext tenant,
    ITenantScope tenantScope,
    ITenantDataProtector protector,
    OAuthStateProtector states,
    GoogleTokenClient google,
    IOptions<GoogleOAuthOptions> options,
    TimeProvider timeProvider,
    IAuditLog audit) : IDestinationOAuth
{
    public async Task<OAuthStartResult> StartAsync(Guid destinationId, Uri redirectUri, Guid userId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(redirectUri);
        var destination = await db.Destinations.SingleOrDefaultAsync(d => d.Id == destinationId, cancellationToken);
        if (destination is null)
        {
            return new OAuthStartResult(OAuthStartOutcome.NotFound);
        }

        var config = DestinationConfigCodec.Unprotect(protector, destination.EncryptedRcloneConfig);
        var now = timeProvider.GetUtcNow();
        var (nonce, nonceHash) = OAuthStateProtector.NewNonce();
        destination.BeginAuthorization(nonceHash, now);
        await db.SaveChangesAsync(cancellationToken);

        var state = states.Protect(new OAuthStatePayload(destination.Id, tenant.TenantId, userId, nonce, now.Add(options.Value.StateLifetime)));
        var query = new Dictionary<string, string>
        {
            ["client_id"] = config.ClientId,
            ["redirect_uri"] = redirectUri.AbsoluteUri,
            ["response_type"] = "code",
            ["scope"] = config.Scope,
            ["access_type"] = "offline",
            ["prompt"] = "consent",
            ["state"] = state,
        };
        var url = options.Value.AuthorizationEndpoint + "?" + string.Join('&', query.Select(p => $"{p.Key}={Uri.EscapeDataString(p.Value)}"));
        return new OAuthStartResult(OAuthStartOutcome.Started, url);
    }

    public async Task<OAuthCompletion> CompleteAsync(string? state, string? code, string? errorCode, Uri redirectUri, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(redirectUri);
        var payload = states.Unprotect(state);
        if (payload is null || payload.ExpiresAt <= timeProvider.GetUtcNow() || !TryEnterTenant(payload.TenantId))
        {
            await WriteFailureAsync(null, null, OAuthCompletion.StateInvalid);
            return new OAuthCompletion(OAuthCompletion.StateInvalid, null);
        }

        var destination = await db.Destinations.SingleOrDefaultAsync(d => d.Id == payload.DestinationId, cancellationToken);
        if (destination is null || !destination.TryConsumeAuthorization(OAuthStateProtector.Hash(payload.Nonce)))
        {
            // The attempt burnt the pending authorisation (replay or guess): persist that.
            if (destination is not null)
            {
                await db.SaveChangesAsync(cancellationToken);
            }

            await WriteFailureAsync(payload.UserId, destination, OAuthCompletion.StateInvalid);
            return new OAuthCompletion(OAuthCompletion.StateInvalid, null);
        }

        var config = DestinationConfigCodec.Unprotect(protector, destination.EncryptedRcloneConfig);
        string failure;
        if (!string.IsNullOrEmpty(errorCode))
        {
            failure = OAuthCompletion.Denied;
        }
        else if (string.IsNullOrEmpty(code))
        {
            failure = OAuthCompletion.ExchangeFailed;
        }
        else
        {
            var exchange = await google.ExchangeCodeAsync(config.ClientId, config.ClientSecret, code, redirectUri, cancellationToken);
            if (exchange.Outcome == TokenExchangeOutcome.Succeeded)
            {
                destination.SetConfiguration(
                    DestinationConfigCodec.Protect(protector, config with { TokenJson = exchange.Token!.ToRcloneJson() }),
                    connected: true,
                    timeProvider.GetUtcNow());
                await db.SaveChangesAsync(cancellationToken);
                await audit.WriteAsync(
                    new AuditEvent(AuditAction.DestinationAuthorized, true)
                    {
                        UserId = payload.UserId,
                        Target = destination.Name,
                        Details = new Dictionary<string, string>
                        {
                            ["destinationId"] = destination.Id.ToString(),
                            ["type"] = destination.Type.ToString(),
                            ["method"] = "oauth",
                        },
                    },
                    CancellationToken.None);
                return new OAuthCompletion(OAuthCompletion.Ok, destination.Id);
            }

            failure = exchange.Outcome == TokenExchangeOutcome.NoRefreshToken ? OAuthCompletion.NoRefreshToken : OAuthCompletion.ExchangeFailed;
        }

        await db.SaveChangesAsync(cancellationToken);
        await WriteFailureAsync(payload.UserId, destination, failure);
        return new OAuthCompletion(failure, destination.Id);
    }

    /// <summary>
    /// The scope takes the tenant of the state. A session of another tenant that happens to be open on this request
    /// makes the state invalid (the scope cannot change tenant).
    /// </summary>
    private bool TryEnterTenant(Guid tenantId)
    {
        if (tenantId == Guid.Empty)
        {
            return false;
        }

        if (tenant.IsResolved)
        {
            return tenant.TenantId == tenantId;
        }

        tenantScope.Enter(tenantId);
        return true;
    }

    private Task WriteFailureAsync(Guid? userId, Destination? destination, string reason)
    {
        var details = new Dictionary<string, string>
        {
            ["reason"] = reason,
            ["method"] = "oauth",
        };
        if (destination is not null)
        {
            details["destinationId"] = destination.Id.ToString();
        }

        return audit.WriteAsync(
            new AuditEvent(AuditAction.DestinationAuthorizationFailed, false) { UserId = userId, Target = destination?.Name, Details = details },
            CancellationToken.None);
    }
}
