namespace BackupHub.Infrastructure.Pki;

/// <summary>Where the internal CA and the agents channel certificate are kept.</summary>
/// <param name="CaDirectory">Folder of <c>ca.crt</c> and <c>ca.key</c> (0700, files 0600).</param>
/// <param name="ChannelDirectory">Folder of the agents channel certificate and key.</param>
/// <param name="ChannelSubjectAltNames">IP addresses and DNS names of the agents channel certificate.</param>
public sealed record CertificateAuthoritySettings(string CaDirectory, string ChannelDirectory, IReadOnlyCollection<string> ChannelSubjectAltNames);
