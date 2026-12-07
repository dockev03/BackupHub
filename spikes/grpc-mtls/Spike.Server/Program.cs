using System.Net;
using System.Security.Cryptography.X509Certificates;
using BackupHub.Spike.Server;

// Manual demo: generates a throwaway CA, writes the client material next to the binary
// and serves the spike gateway. Usage: Spike.Server [port] [output-dir]
var port = args.Length > 0 ? int.Parse(args[0], System.Globalization.CultureInfo.InvariantCulture) : 5443;
var output = args.Length > 1 ? args[1] : Path.Combine(AppContext.BaseDirectory, "spike-certs");
Directory.CreateDirectory(output);

using var ca = TestCertificateAuthority.Create();
using var serverCert = ca.IssueServerCertificate();
using var good = ca.IssueClientCertificate("agent-demo");
using var rogueCa = TestCertificateAuthority.Create("Rogue CA");
using var rogue = rogueCa.IssueClientCertificate("agent-rogue");

await File.WriteAllTextAsync(Path.Combine(output, "ca.pem"), ca.RootCertificate.ExportCertificatePem()).ConfigureAwait(false);
await File.WriteAllBytesAsync(Path.Combine(output, "agent-demo.pfx"), good.Export(X509ContentType.Pkcs12)).ConfigureAwait(false);
await File.WriteAllBytesAsync(Path.Combine(output, "agent-rogue.pfx"), rogue.Export(X509ContentType.Pkcs12)).ConfigureAwait(false);

await using var app = SpikeServerHost.Build(serverCert, ca.RootCertificate, port, IPAddress.Any);
await app.StartAsync().ConfigureAwait(false);
Console.WriteLine($"Spike gateway listening on {SpikeServerHost.GetAddress(app)}; client material in {output}");
await app.WaitForShutdownAsync().ConfigureAwait(false);
