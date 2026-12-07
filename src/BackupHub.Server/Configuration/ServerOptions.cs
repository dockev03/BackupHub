using System.ComponentModel.DataAnnotations;

namespace BackupHub.Server.Configuration;

/// <summary>Root section <c>BackupHub</c>.</summary>
public sealed class ServerOptions
{
    public const string SectionName = "BackupHub";

    /// <summary>URL the operator uses to reach the UI (links, e-mails). Optional; its host is added to the certificate names.</summary>
    public Uri? PublicUrl { get; set; }

    /// <summary>Folder holding persistent server files (<c>tls/</c>, later <c>keys/</c> and <c>ca/</c>). Relative paths start at the content root.</summary>
    [Required]
    public string DataDirectory { get; set; } = "data";

    /// <summary>Comma-separated IP addresses or CIDR networks of trusted reverse proxies. Empty: no <c>X-Forwarded-*</c> header is honoured.</summary>
    public string TrustedProxies { get; set; } = string.Empty;
}

/// <summary>Section <c>BackupHub:Ui</c>: how Kestrel exposes the UI and the API (ADR-0012).</summary>
public sealed class UiOptions
{
    public const string SectionName = "BackupHub:Ui";

    /// <summary>HTTPS port. Empty disables HTTPS, which is only allowed with <see cref="AllowInsecureHttp"/>.</summary>
    [Range(1, 65535)]
    public int? HttpsPort { get; set; } = 8443;

    /// <summary>HTTP port. Empty disables HTTP. Redirects to HTTPS unless <see cref="AllowInsecureHttp"/> is set.</summary>
    [Range(1, 65535)]
    public int? HttpPort { get; set; } = 8080;

    /// <summary>Serves the application over plain HTTP (trusted network or TLS-terminating proxy only).</summary>
    public bool AllowInsecureHttp { get; set; }

    public UiTlsOptions Tls { get; set; } = new();
}

/// <summary>Section <c>BackupHub:Ui:Tls</c>.</summary>
public sealed class UiTlsOptions
{
    /// <summary>PEM certificate supplied by the operator. Empty: a self-signed certificate is generated in <c>data/tls</c>.</summary>
    public string? CertificatePath { get; set; }

    /// <summary>PEM private key of <see cref="CertificatePath"/>, when it is not in the same file.</summary>
    public string? KeyPath { get; set; }

    /// <summary>Comma-separated IP addresses and DNS names of the generated certificate. Default: the host of <c>PublicUrl</c>, or the local names.</summary>
    public string SubjectAltNames { get; set; } = string.Empty;
}
