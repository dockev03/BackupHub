using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using BackupHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;

namespace BackupHub.Infrastructure.Identity;

/// <summary>
/// Identity keeps two-factor recovery codes in clear text; SECURITY.md S1 requires them hashed.
/// Codes are random and high-entropy, so an unsalted SHA-256 is enough: only their hashes are stored,
/// and redemption compares hashes.
/// </summary>
public sealed class HashedRecoveryCodesUserStore(BackupHubDbContext context, IdentityErrorDescriber? describer = null)
    : UserStore<ApplicationUser, IdentityRole<Guid>, BackupHubDbContext, Guid>(context, describer)
{
    public override Task ReplaceCodesAsync(ApplicationUser user, IEnumerable<string> recoveryCodes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(recoveryCodes);
        return base.ReplaceCodesAsync(user, recoveryCodes.Select(Hash).ToList(), cancellationToken);
    }

    public override Task<bool> RedeemCodeAsync(ApplicationUser user, string code, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(code);
        return base.RedeemCodeAsync(user, Hash(code), cancellationToken);
    }

    /// <summary>Same normalisation for stored and typed codes: case and surrounding spaces do not matter.</summary>
    internal static string Hash(string code)
    {
        var normalized = code.Trim().ToUpper(CultureInfo.InvariantCulture);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
    }
}
