using System.Security.Claims;
using BackupHub.Infrastructure.Tenants;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace BackupHub.Infrastructure.Identity;

/// <summary>
/// Adds the tenant claim at sign-in. The security stamp revalidation rebuilds the principal through this factory,
/// so the claim survives it.
/// </summary>
public sealed class TenantClaimsPrincipalFactory(
    UserManager<ApplicationUser> userManager,
    RoleManager<IdentityRole<Guid>> roleManager,
    IOptions<IdentityOptions> options)
    : UserClaimsPrincipalFactory<ApplicationUser, IdentityRole<Guid>>(userManager, roleManager, options)
{
    protected override async Task<ClaimsIdentity> GenerateClaimsAsync(ApplicationUser user)
    {
        ArgumentNullException.ThrowIfNull(user);
        var identity = await base.GenerateClaimsAsync(user);
        identity.AddClaim(new Claim(TenantClaims.Type, user.TenantId.ToString()));
        return identity;
    }
}
