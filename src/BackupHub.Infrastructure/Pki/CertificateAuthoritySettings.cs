namespace BackupHub.Infrastructure.Pki;

/// <summary>Where the internal CA and the agents channel certificate are kept.</summary>
/// <param name="CaDirectory">Folder of <c>ca.crt</c> and <c>ca.key</c> (0700, files 0600).</param>
/// <param name="ChannelDirectory">Folder of the agents channel certificate and key.</param>
/// <param name="ChannelSubjectAltNames">IP addresses and DNS names of the agents channel certificate.</param>
/// <param name="KeyProtection">
/// Certificates encrypting <c>ca.key</c> and <c>server.key</c> at rest (S3, S5); null only when the key ring is
/// explicitly left unprotected (development).
/// </param>
public sealed record CertificateAuthoritySettings(
    string CaDirectory,
    string ChannelDirectory,
    IReadOnlyCollection<string> ChannelSubjectAltNames,
    KeyWrapCertificates? KeyProtection = null);
