using System.Text.RegularExpressions;
using BackupHub.Contracts.V1;

namespace BackupHub.Agent.Updates;

/// <summary>
/// An <c>UpdateAgent</c> command whose fields have the forms the agent accepts (10b-2). Nothing here is trusted: the
/// signature decides what the package is (S11); the size and SHA-256 only bound and check the download.
/// </summary>
public sealed partial record UpdateRequest(Guid UpdateId, string Version, long SizeBytes, string Sha256, string Signature)
{
    /// <summary>Largest package the agent downloads: an MSI holds the agent, the tray client, restic and rclone.</summary>
    public const long MaxPackageBytes = 512L * 1024 * 1024;

    /// <summary>Largest <c>.minisig</c> file, as for <see cref="MinisignSignature"/>.</summary>
    public const int MaxSignatureLength = 2048;

    public static UpdateRequest? TryCreate(UpdateAgent message, out string error)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (!Guid.TryParseExact(message.UpdateId, "D", out var updateId) || updateId == Guid.Empty)
        {
            error = "Invalid update id.";
            return null;
        }

        if (!VersionPattern().IsMatch(message.Version))
        {
            error = "Invalid version.";
            return null;
        }

        if (message.SizeBytes is 0 or > MaxPackageBytes)
        {
            error = $"The package size must be between 1 byte and {MaxPackageBytes / (1024 * 1024)} MiB.";
            return null;
        }

        if (!Sha256Pattern().IsMatch(message.Sha256))
        {
            error = "Invalid SHA-256.";
            return null;
        }

        if (message.Signature.Length is 0 or > MaxSignatureLength)
        {
            error = "Invalid signature.";
            return null;
        }

        error = string.Empty;
        return new UpdateRequest(updateId, message.Version, (long)message.SizeBytes, message.Sha256.ToLowerInvariant(), message.Signature);
    }

    [GeneratedRegex(@"\A[0-9]{1,9}\.[0-9]{1,9}\.[0-9]{1,9}\z", RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();

    [GeneratedRegex(@"\A[0-9A-Fa-f]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256Pattern();
}
