using System.Text.Json;
using BackupHub.Application.Destinations;
using BackupHub.Application.Tenants;

namespace BackupHub.Infrastructure.Destinations;

/// <summary>Encrypts and decrypts the OAuth client and token of a destination with the tenant's key (S5, S19).</summary>
internal static class DestinationConfigCodec
{
    public const string Purpose = "destination-config";

    public static string Protect(ITenantDataProtector protector, DestinationConfig config)
    {
        ArgumentNullException.ThrowIfNull(protector);
        ArgumentNullException.ThrowIfNull(config);
        return protector.Protect(Purpose, JsonSerializer.Serialize(config));
    }

    public static DestinationConfig Unprotect(ITenantDataProtector protector, string payload)
    {
        ArgumentNullException.ThrowIfNull(protector);
        return JsonSerializer.Deserialize<DestinationConfig>(protector.Unprotect(Purpose, payload))
            ?? throw new InvalidOperationException("The destination configuration is empty.");
    }
}
