namespace BackupHub.Infrastructure.Tls;

/// <summary>Where the UI certificate comes from.</summary>
/// <param name="CertificatePath">PEM certificate supplied by the operator; <c>null</c> to use a generated self-signed one.</param>
/// <param name="KeyPath">PEM private key of <paramref name="CertificatePath"/>; <c>null</c> when the key is in the same file.</param>
/// <param name="DataDirectory">Folder that stores the generated certificate (<c>server.crt</c> and <c>server.key</c>).</param>
/// <param name="SubjectAltNames">IP addresses and DNS names for the generated certificate.</param>
public sealed record TlsCertificateSettings(
    string? CertificatePath,
    string? KeyPath,
    string DataDirectory,
    IReadOnlyCollection<string> SubjectAltNames);
