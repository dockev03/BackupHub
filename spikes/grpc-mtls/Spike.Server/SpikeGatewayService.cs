using Grpc.Core;
using Microsoft.AspNetCore.Authorization;

namespace BackupHub.Spike.Server;

public sealed class SpikeGatewayService : SpikeGateway.SpikeGatewayBase
{
    [AllowAnonymous]
    public override Task<PingReply> PublicPing(PingRequest request, ServerCallContext context)
        => Task.FromResult(new PingReply { Nonce = request.Nonce });

    [Authorize]
    public override Task<PingReply> SecurePing(PingRequest request, ServerCallContext context)
        => Task.FromResult(new PingReply { Nonce = request.Nonce, ClientIdentity = Identity(context) });

    [Authorize]
    public override async Task Connect(
        IAsyncStreamReader<AgentFrame> requestStream,
        IServerStreamWriter<ServerFrame> responseStream,
        ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(requestStream);
        ArgumentNullException.ThrowIfNull(responseStream);
        ArgumentNullException.ThrowIfNull(context);

        var identity = Identity(context);
        var ct = context.CancellationToken;

        // Server-initiated frame: proves the server can push without a prior request.
        await responseStream.WriteAsync(new ServerFrame { Sequence = 0, ClientIdentity = identity }, ct).ConfigureAwait(false);

        try
        {
            await foreach (var frame in requestStream.ReadAllAsync(ct).ConfigureAwait(false))
            {
                await responseStream.WriteAsync(new ServerFrame { Sequence = frame.Sequence, ClientIdentity = identity }, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            // The agent went away (network cut, process stopped). Normal end of session.
        }
    }

    private static string Identity(ServerCallContext context)
        => context.GetHttpContext().Connection.ClientCertificate?.GetNameInfo(
            System.Security.Cryptography.X509Certificates.X509NameType.SimpleName, forIssuer: false) ?? string.Empty;
}
