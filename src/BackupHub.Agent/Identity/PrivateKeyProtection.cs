using System.Security.Cryptography;
using System.Text;

namespace BackupHub.Agent.Identity;

/// <summary>
/// How the agent's private key is stored: on Windows, encrypted with DPAPI (machine scope) in a folder restricted
/// to SYSTEM and Administrators; on Unix, PKCS#8 PEM in a <c>0600</c> file of a <c>0700</c> folder (SECURITY.md).
/// </summary>
internal static class PrivateKeyProtection
{
    /// <summary>Ties the DPAPI blob to this use: another application's blob cannot be swapped in.</summary>
    private static readonly byte[] Entropy = Encoding.ASCII.GetBytes("BackupHub.Agent.Identity.v1");

    public static byte[] Protect(ECDsa key)
    {
        if (OperatingSystem.IsWindows())
        {
            var pkcs8 = key.ExportPkcs8PrivateKey();
            try
            {
                return ProtectedData.Protect(pkcs8, Entropy, DataProtectionScope.LocalMachine);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(pkcs8);
            }
        }

        return Encoding.ASCII.GetBytes(key.ExportPkcs8PrivateKeyPem());
    }

    public static ECDsa Unprotect(byte[] stored)
    {
        var key = ECDsa.Create();
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var pkcs8 = ProtectedData.Unprotect(stored, Entropy, DataProtectionScope.LocalMachine);
                try
                {
                    key.ImportPkcs8PrivateKey(pkcs8, out _);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(pkcs8);
                }
            }
            else
            {
                key.ImportFromPem(Encoding.ASCII.GetString(stored));
            }

            return key;
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }
}
