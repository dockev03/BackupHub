using System.Security.Cryptography;
using BackupHub.Application.Alerts;
using BackupHub.Application.Tenants;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BackupHub.Infrastructure.Alerts;

/// <summary>Reads the SMTP settings of the tenant in scope and decrypts the password.</summary>
internal static class EmailConnection
{
    internal const string PasswordPurpose = "smtp-password";

    /// <summary>Null when no server is configured.</summary>
    /// <exception cref="CryptographicException">The Data Protection keys were lost.</exception>
    public static async Task<SmtpConnection?> LoadAsync(BackupHubDbContext db, ITenantDataProtector protector, CancellationToken cancellationToken)
    {
        var settings = await db.EmailSettings.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        if (settings is null || settings.Host.Length == 0)
        {
            return null;
        }

        var password = settings.PasswordProtected is null ? null : protector.Unprotect(PasswordPurpose, settings.PasswordProtected);
        return new SmtpConnection(settings.Host, settings.Port, settings.Security, settings.Username, password, settings.FromAddress, settings.FromName);
    }
}
