using System.Security.Cryptography.X509Certificates;
using BackupHub.Spike;
using BackupHub.Spike.Client;
using Grpc.Core;

// Manual demo. Usage: Spike.Client <address> <ca.pem> [client.pfx]
if (args.Length < 2)
{
    Console.Error.WriteLine("Usage: Spike.Client <https://host:port> <ca.pem> [client.pfx]");
    return 2;
}

var address = new Uri(args[0]);
using var caRoot = X509Certificate2.CreateFromPem(await File.ReadAllTextAsync(args[1]).ConfigureAwait(false));
using var clientCert = args.Length > 2 ? X509CertificateLoader.LoadPkcs12FromFile(args[2], password: null) : null;
using var channel = SpikeChannelFactory.Create(address, caRoot, clientCert);
var client = new SpikeGateway.SpikeGatewayClient(channel);

var anonymous = await client.PublicPingAsync(new PingRequest { Nonce = "public" });
Console.WriteLine($"PublicPing ok (nonce={anonymous.Nonce})");

try
{
    var secure = await client.SecurePingAsync(new PingRequest { Nonce = "secure" });
    Console.WriteLine($"SecurePing ok as '{secure.ClientIdentity}'");
}
catch (RpcException ex)
{
    Console.WriteLine($"SecurePing refused: {ex.StatusCode}");
    return 1;
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

var connection = new ResilientAgentConnection(channel, new ResilientAgentConnectionOptions { HeartbeatInterval = TimeSpan.FromSeconds(2) });
connection.FrameReceived += (_, frame) => Console.WriteLine(
    $"frame #{frame.Sequence} (sessions={connection.Sessions}, failures={connection.TransportFailures})");
await connection.RunAsync(cts.Token).ConfigureAwait(false);
return 0;
