using BackupHub.Application.Destinations;
using BackupHub.Domain.Destinations;

namespace BackupHub.Infrastructure.Destinations;

/// <summary>
/// An rclone remote defined by environment variables only (<c>RCLONE_CONFIG_&lt;NAME&gt;_*</c>): nothing is written on
/// the agent's disk, secrets never appear in a command line (S5).
/// </summary>
/// <param name="Name">The remote name, upper case in the variables, lower case in the remote string.</param>
public sealed record RcloneRemote(string Name, IReadOnlyDictionary<string, string> Environment)
{
    /// <summary>The root of the remote: <c>name:</c>.</summary>
    public string Root => Name.ToLowerInvariant() + ":";

    public sealed override string ToString() => $"RcloneRemote {{ Name = {Name}, *** }}";
}

/// <summary>
/// The destination adapter: the only place that knows how each destination type maps to rclone (prepares F10).
/// </summary>
public static class RcloneRemotes
{
    /// <summary>Name of the Google Drive remote (PHASE-04: <c>RCLONE_CONFIG_BHGDRIVE_*</c>).</summary>
    public const string GoogleDriveName = "BHGDRIVE";

    /// <returns>Null when the destination cannot be used yet (no token).</returns>
    public static RcloneRemote? For(DestinationSecrets destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (destination.Status != DestinationStatus.Connected || destination.Config.TokenJson is null)
        {
            return null;
        }

        return destination.Type switch
        {
            DestinationType.GoogleDrive => GoogleDrive(destination.Config),
            _ => null,
        };
    }

    /// <summary>rclone adds this prefix itself to its <c>scope</c> option: it takes <c>drive.file</c>, not the URL.</summary>
    private const string GoogleScopePrefix = "https://www.googleapis.com/auth/";

    /// <summary>The scope as rclone's <c>scope</c> option takes it.</summary>
    public static string RcloneDriveScope(string oauthScope)
    {
        ArgumentNullException.ThrowIfNull(oauthScope);
        return oauthScope.StartsWith(GoogleScopePrefix, StringComparison.Ordinal) ? oauthScope[GoogleScopePrefix.Length..] : oauthScope;
    }

    private static RcloneRemote GoogleDrive(DestinationConfig config)
    {
        const string prefix = "RCLONE_CONFIG_" + GoogleDriveName + "_";
        return new RcloneRemote(GoogleDriveName, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [prefix + "TYPE"] = "drive",
            [prefix + "CLIENT_ID"] = config.ClientId,
            [prefix + "CLIENT_SECRET"] = config.ClientSecret,
            [prefix + "SCOPE"] = RcloneDriveScope(config.Scope),
            [prefix + "TOKEN"] = config.TokenJson!,
        });
    }
}
