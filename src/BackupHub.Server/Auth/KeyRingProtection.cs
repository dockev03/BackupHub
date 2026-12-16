using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Xml.Linq;
using BackupHub.Server.Configuration;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;
using Microsoft.Extensions.Options;

namespace BackupHub.Server.Auth;

/// <summary>
/// Brings the key ring files under the configured certificate at startup (SECURITY.md S5): keys written in clear by an
/// earlier version, and keys encrypted with the previous certificate (rotation), are encrypted with the current one.
/// The key ids do not change, so every payload protected with them stays readable. Each rewrite is checked by decrypting
/// it before it atomically replaces the file.
/// </summary>
internal sealed partial class KeyRingProtection(
    IServiceProvider services,
    IOptions<ServerOptions> server,
    IHostEnvironment environment,
    ILoggerFactory loggerFactory,
    ILogger<KeyRingProtection> logger) : IHostedService
{
    private static readonly XNamespace DataProtection = "http://schemas.asp.net/2015/03/dataProtection";
    private static readonly XNamespace XmlDsig = "http://www.w3.org/2000/09/xmldsig#";
    private static readonly XName RequiresEncryption = DataProtection + "requiresEncryption";
    private static readonly XName EncryptedSecret = DataProtection + "encryptedSecret";

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var certificates = services.GetService<DataProtectionCertificates>();
        if (certificates is null)
        {
            LogUnprotected(logger);
            return Task.CompletedTask;
        }

        var directory = AuthSetup.KeysDirectory(server.Value, environment);
        if (!Directory.Exists(directory))
        {
            return Task.CompletedTask;
        }

        var encryptor = new CertificateXmlEncryptor(certificates.Current, loggerFactory);
        var decryptor = new EncryptedXmlDecryptor(services);
        var currentHash = certificates.Current.GetCertHashString(HashAlgorithmName.SHA256);
        foreach (var path in Directory.EnumerateFiles(directory, "*.xml"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            ProtectFile(path, encryptor, decryptor, currentHash);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private void ProtectFile(string path, CertificateXmlEncryptor encryptor, EncryptedXmlDecryptor decryptor, string currentHash)
    {
        var document = XDocument.Load(path, LoadOptions.PreserveWhitespace);
        var changed = false;
        var name = Path.GetFileName(path);

        foreach (var plain in document.Descendants().Where(IsPlainSecret).ToList())
        {
            plain.ReplaceWith(Encrypt(plain, encryptor, decryptor));
            changed = true;
            LogEncrypted(logger, name);
        }

        foreach (var secret in document.Descendants(EncryptedSecret).ToList())
        {
            var hash = EncryptingCertificateHash(secret);
            if (hash is null || hash == currentHash)
            {
                continue;
            }

            XElement plain;
            try
            {
                plain = decryptor.Decrypt(secret.Elements().Single());
            }
            catch (CryptographicException)
            {
                // Removing the previous certificate too early: the key stays as it is, its payloads are unreadable.
                LogUnknownCertificate(logger, name, hash);
                continue;
            }

            secret.ReplaceWith(Encrypt(plain, encryptor, decryptor));
            changed = true;
            LogReencrypted(logger, name);
        }

        if (changed)
        {
            Replace(path, document);
        }
    }

    private static bool IsPlainSecret(XElement element) =>
        string.Equals((string?)element.Attribute(RequiresEncryption), "true", StringComparison.OrdinalIgnoreCase)
        && !element.Ancestors(EncryptedSecret).Any();

    /// <summary>Same shape as the key manager's own encrypted secrets, checked by decrypting it back.</summary>
    private static XElement Encrypt(XElement plain, CertificateXmlEncryptor encryptor, EncryptedXmlDecryptor decryptor)
    {
        var info = encryptor.Encrypt(plain);
        var decrypted = decryptor.Decrypt(info.EncryptedElement);
        if (!XNode.DeepEquals(Normalized(plain), Normalized(decrypted)))
        {
            throw new InvalidOperationException("A Data Protection key could not be encrypted reliably: the key ring was left unchanged.");
        }

        return new XElement(
            EncryptedSecret,
            new XAttribute("decryptorType", info.DecryptorType.AssemblyQualifiedName!),
            info.EncryptedElement);
    }

    /// <summary>
    /// The content only: comments, indentation and namespace declarations, whose order the encryption does not keep, are
    /// left out; attributes are sorted.
    /// </summary>
    private static XElement Normalized(XElement element)
    {
        var copy = new XElement(element);
        copy.DescendantNodes().Where(node => node is XComment || (node is XText text && string.IsNullOrWhiteSpace(text.Value))).ToList()
            .ForEach(node => node.Remove());
        foreach (var each in copy.DescendantsAndSelf())
        {
            var attributes = each.Attributes().Where(attribute => !attribute.IsNamespaceDeclaration)
                .OrderBy(attribute => attribute.Name.ToString(), StringComparer.Ordinal)
                .Select(attribute => new XAttribute(attribute.Name, attribute.Value))
                .ToList();
            each.ReplaceAttributes(attributes);
        }

        return copy;
    }

    /// <summary>SHA-256 of the certificate named in the encrypted key, or null for another kind of encryption.</summary>
    private static string? EncryptingCertificateHash(XElement secret)
    {
        var encoded = secret.Descendants(XmlDsig + "X509Certificate").FirstOrDefault()?.Value;
        if (encoded is null)
        {
            return null;
        }

        using var certificate = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(encoded));
        return certificate.GetCertHashString(HashAlgorithmName.SHA256);
    }

    private static void Replace(string path, XDocument document)
    {
        var temporary = path + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using (var stream = new FileStream(temporary, options))
        {
            document.Save(stream, SaveOptions.DisableFormatting);
            stream.Flush(flushToDisk: true);
        }

        File.Move(temporary, path, overwrite: true);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message =
        "The Data Protection key ring is stored unencrypted (BackupHub:DataProtection:AllowUnprotectedKeys): anyone reading the "
        + "data volume and the database can decrypt the stored secrets. Configure BackupHub:DataProtection:CertificatePath.")]
    private static partial void LogUnprotected(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Data Protection key file {File} was unencrypted: now encrypted with the certificate.")]
    private static partial void LogEncrypted(ILogger logger, string file);

    [LoggerMessage(Level = LogLevel.Information, Message = "Data Protection key file {File} re-encrypted from the previous certificate.")]
    private static partial void LogReencrypted(ILogger logger, string file);

    [LoggerMessage(Level = LogLevel.Error, Message =
        "Data Protection key file {File} is encrypted with a certificate that is not configured (SHA-256 {Certificate}): the secrets "
        + "it protects are unreadable. Set BackupHub:DataProtection:PreviousCertificatePath to that certificate.")]
    private static partial void LogUnknownCertificate(ILogger logger, string file, string certificate);
}
