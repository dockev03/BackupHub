using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BackupHub.Server.Configuration;
using Microsoft.Extensions.Options;

namespace BackupHub.Server.Auth;

/// <summary>Certificates protecting the Data Protection key ring (SECURITY.md S5), loaded once at startup.</summary>
internal sealed class DataProtectionCertificates
{
    public const int MinimumKeySize = 2048;

    private const string Section = DataProtectionKeyOptions.SectionName;

    private DataProtectionCertificates(X509Certificate2 current, X509Certificate2? previous)
    {
        Current = current;
        Previous = previous;
    }

    /// <summary>Encrypts new keys and re-encrypts the older ones.</summary>
    public X509Certificate2 Current { get; }

    /// <summary>Certificate being rotated out: it only decrypts.</summary>
    public X509Certificate2? Previous { get; }

    public X509Certificate2[] All => Previous is null ? [Current] : [Current, Previous];

    /// <summary>
    /// Loads the configured certificates. Returns null when none is configured or when one is invalid; the reasons are
    /// added to <paramref name="failures"/> (never a password).
    /// </summary>
    public static DataProtectionCertificates? TryLoad(DataProtectionKeyOptions options, string contentRoot, List<string> failures)
    {
        var start = failures.Count;
        if (string.IsNullOrWhiteSpace(options.CertificatePath))
        {
            if (!options.AllowUnprotectedKeys)
            {
                failures.Add($"{Section}:CertificatePath is required: the Data Protection key ring must be protected by a certificate "
                    + $"(see docs/DEPLOYMENT.md). Set {Section}:AllowUnprotectedKeys=true to store it unencrypted (development only).");
            }

            if (HasPassword(options.CertificatePassword, options.CertificatePasswordFile))
            {
                failures.Add($"{Section}:CertificatePassword and CertificatePasswordFile require {Section}:CertificatePath.");
            }

            if (!string.IsNullOrWhiteSpace(options.PreviousCertificatePath))
            {
                failures.Add($"{Section}:PreviousCertificatePath requires {Section}:CertificatePath.");
            }

            return null;
        }

        var current = Load("Certificate", options.CertificatePath, options.CertificatePassword, options.CertificatePasswordFile, contentRoot, failures);
        X509Certificate2? previous = null;
        if (!string.IsNullOrWhiteSpace(options.PreviousCertificatePath))
        {
            previous = Load(
                "PreviousCertificate",
                options.PreviousCertificatePath,
                options.PreviousCertificatePassword,
                options.PreviousCertificatePasswordFile,
                contentRoot,
                failures);
        }
        else if (HasPassword(options.PreviousCertificatePassword, options.PreviousCertificatePasswordFile))
        {
            failures.Add($"{Section}:PreviousCertificatePassword and PreviousCertificatePasswordFile require {Section}:PreviousCertificatePath.");
        }

        if (failures.Count > start || current is null)
        {
            current?.Dispose();
            previous?.Dispose();
            return null;
        }

        if (previous is not null && previous.Thumbprint == current.Thumbprint)
        {
            previous.Dispose();
            previous = null;
        }

        return new DataProtectionCertificates(current, previous);
    }

    private static bool HasPassword(string? password, string? passwordFile) =>
        !string.IsNullOrEmpty(password) || !string.IsNullOrWhiteSpace(passwordFile);

    private static X509Certificate2? Load(string name, string path, string? password, string? passwordFile, string contentRoot, List<string> failures)
    {
        var setting = $"{Section}:{name}Path";
        if (!string.IsNullOrEmpty(password) && !string.IsNullOrWhiteSpace(passwordFile))
        {
            failures.Add($"{Section}:{name}Password and {Section}:{name}PasswordFile are exclusive.");
            return null;
        }

        if (!string.IsNullOrWhiteSpace(passwordFile))
        {
            try
            {
                password = File.ReadAllText(Path.GetFullPath(passwordFile, contentRoot)).TrimEnd('\r', '\n');
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                failures.Add($"{Section}:{name}PasswordFile cannot be read: {e.GetType().Name}.");
                return null;
            }
        }

        X509Certificate2 certificate;
        try
        {
            // Ephemeral keys stay in memory; Windows (tests only) needs a key set to decrypt with.
            var flags = OperatingSystem.IsWindows() ? X509KeyStorageFlags.DefaultKeySet : X509KeyStorageFlags.EphemeralKeySet;
            certificate = X509CertificateLoader.LoadPkcs12FromFile(Path.GetFullPath(path, contentRoot), password, flags);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            failures.Add($"{setting} cannot be read: {e.GetType().Name}.");
            return null;
        }
        catch (CryptographicException)
        {
            failures.Add($"{setting} cannot be opened: not a PKCS#12 file, or wrong password.");
            return null;
        }

        using var key = certificate.GetRSAPrivateKey();
        if (key is null)
        {
            failures.Add($"{setting} must hold an RSA private key.");
        }
        else if (key.KeySize < MinimumKeySize)
        {
            failures.Add($"{setting}: the RSA key must have at least {MinimumKeySize} bits.");
        }
        else
        {
            return certificate;
        }

        certificate.Dispose();
        return null;
    }
}

/// <summary>Refuses to start when the key ring certificate is missing or unusable (ValidateOnStart).</summary>
internal sealed class DataProtectionKeyOptionsValidator(IHostEnvironment environment) : IValidateOptions<DataProtectionKeyOptions>
{
    public ValidateOptionsResult Validate(string? name, DataProtectionKeyOptions options)
    {
        var failures = new List<string>();
        var certificates = DataProtectionCertificates.TryLoad(options, environment.ContentRootPath, failures);
        if (certificates is not null)
        {
            foreach (var certificate in certificates.All)
            {
                certificate.Dispose();
            }
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
