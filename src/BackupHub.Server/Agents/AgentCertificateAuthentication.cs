using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BackupHub.Application.Agents;
using BackupHub.Application.Tenants;
using BackupHub.Infrastructure.Tenants;
using Microsoft.AspNetCore.Authentication.Certificate;
using Microsoft.Extensions.Options;

namespace BackupHub.Server.Agents;

/// <summary>
/// Authentication of the agents by their client certificate (ADR-0002, SECURITY.md S3). Kestrel accepts any
/// certificate at the TLS layer so that <c>Enroll</c> stays reachable; this handler then requires a chain to the
/// internal CA only (never the OS store), a valid period, client auth use, a certificate known and not revoked in the
/// database, an <c>Active</c> agent and <c>CN</c> = agent id. The identity and the tenant come from the certificate
/// only (S19).
/// </summary>
internal static class AgentCertificateAuthentication
{
    public const string Scheme = "AgentCertificate";

    public const string Policy = "Agent";

    /// <summary>The agent id, from the certificate.</summary>
    public const string AgentIdClaimType = "agent_id";

    public static IServiceCollection AddAgentCertificateAuthentication(this IServiceCollection services)
    {
        services.AddAuthentication().AddCertificate(Scheme, options =>
        {
            options.AllowedCertificateTypes = CertificateTypes.Chained;
            options.ChainTrustValidationMode = X509ChainTrustMode.CustomRootTrust;
            // Revocation is decided by the database (thumbprint lookup below), not by CRL or OCSP.
            options.RevocationMode = X509RevocationMode.NoCheck;
            options.ValidateCertificateUse = true;
            options.ValidateValidityPeriod = true;
            options.Events = new CertificateAuthenticationEvents
            {
                OnCertificateValidated = ValidateAgentAsync,
                // The handler answers 403 by default; 401 maps to gRPC Unauthenticated, which the agent treats as
                // fatal (no reconnection loop with a refused certificate).
                OnChallenge = static context =>
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    context.HandleResponse();
                    return Task.CompletedTask;
                },
            };
        });

        services.AddOptions<CertificateAuthenticationOptions>(Scheme).Configure<ICertificateAuthority>((options, authority) =>
            options.CustomTrustStore.Add(X509CertificateLoader.LoadCertificate(authority.CertificateDer)));

        services.AddAuthorizationBuilder().AddPolicy(Policy, policy => policy
            .AddAuthenticationSchemes(Scheme)
            .RequireAuthenticatedUser()
            .RequireClaim(AgentIdClaimType)
            .RequireClaim(TenantClaims.Type));
        return services;
    }

    /// <summary>The agent and tenant of an authenticated agents channel call, or null.</summary>
    public static AgentCertificateOwner? FromPrincipal(ClaimsPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);
        return Guid.TryParse(principal.FindFirstValue(AgentIdClaimType), out var agentId)
            && Guid.TryParse(principal.FindFirstValue(TenantClaims.Type), out var tenantId)
            && agentId != Guid.Empty
            && tenantId != Guid.Empty
                ? new AgentCertificateOwner(agentId, tenantId)
                : null;
    }

    private static async Task ValidateAgentAsync(CertificateValidatedContext context)
    {
        var certificate = context.ClientCertificate;
        var directory = context.HttpContext.RequestServices.GetRequiredService<IPlatformAgentDirectory>();
        var owner = await directory.ResolveActiveAgentByCertificateAsync(
            certificate.GetCertHashString(HashAlgorithmName.SHA256), context.HttpContext.RequestAborted);
        if (owner is null
            || !Guid.TryParse(certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false), out var named)
            || named != owner.AgentId)
        {
            context.Fail("Unknown, revoked or inactive agent certificate.");
            return;
        }

        context.Principal = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(AgentIdClaimType, owner.AgentId.ToString()),
                new Claim(TenantClaims.Type, owner.TenantId.ToString()),
            ],
            context.Scheme.Name));
        context.Success();
    }
}
