using Microsoft.Extensions.Logging;

namespace BackupHub.Infrastructure.Pki;

/// <summary>Logs how a protected key file was found (never its content).</summary>
internal static partial class KeyFileLog
{
    public static void Report(ILogger logger, KeyFileState state, string file)
    {
        switch (state)
        {
            case KeyFileState.Encrypted:
                LogEncrypted(logger, file);
                break;
            case KeyFileState.Reencrypted:
                LogReencrypted(logger, file);
                break;
            case KeyFileState.Unprotected:
                LogUnprotected(logger, file);
                break;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Encrypted the private key {File} with the key ring certificate: delete or protect the volume backups taken before, they hold it in clear")]
    private static partial void LogEncrypted(ILogger logger, string file);

    [LoggerMessage(Level = LogLevel.Information, Message = "Re-encrypted the private key {File} with the current key ring certificate")]
    private static partial void LogReencrypted(ILogger logger, string file);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The private key {File} is stored unencrypted: no key ring certificate is configured (development only)")]
    private static partial void LogUnprotected(ILogger logger, string file);
}
