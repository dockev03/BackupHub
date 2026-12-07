using BackupHub.Infrastructure.Tls;
using BackupHub.Server.Configuration;

namespace BackupHub.Server.Hosting;

internal static class TlsSetup
{
    private static readonly string[] LocalNames = ["localhost", "127.0.0.1", "::1"];

    /// <summary>Builds the certificate settings from the options; relative paths start at the content root.</summary>
    public static TlsCertificateSettings CreateSettings(ServerOptions server, UiOptions ui, string contentRoot)
    {
        var names = ConfigurationLists.Split(ui.Tls.SubjectAltNames).ToList();
        if (server.PublicUrl is { IsAbsoluteUri: true } publicUrl && !names.Contains(publicUrl.IdnHost, StringComparer.OrdinalIgnoreCase))
        {
            names.Add(publicUrl.IdnHost);
        }

        if (names.Count == 0)
        {
            names.AddRange(LocalNames);
        }

        return new TlsCertificateSettings(
            ResolvePath(ui.Tls.CertificatePath, contentRoot),
            ResolvePath(ui.Tls.KeyPath, contentRoot),
            Path.Combine(ResolvePath(server.DataDirectory, contentRoot)!, "tls"),
            names);
    }

    private static string? ResolvePath(string? path, string contentRoot) =>
        string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path, contentRoot);
}
