using BackupHub.Contracts.V1;
using Grpc.Net.Client;

namespace BackupHub.Agent.Destinations;

/// <summary>Fetches the secrets of a destination for the request being answered (<c>GetDestinationSecrets</c>, mTLS).</summary>
public interface IDestinationSecretsClient
{
    /// <exception cref="Grpc.Core.RpcException">The server refused (no pending test, unusable destination) or is unreachable.</exception>
    Task<GetDestinationSecretsResponse> GetAsync(string destinationId, string correlationId, CancellationToken cancellationToken);
}

/// <summary>On the channel of the open stream: same certificate, same server.</summary>
public sealed class GrpcDestinationSecretsClient(GrpcChannel channel) : IDestinationSecretsClient
{
    /// <summary>The server answers from its database: a short delay is enough.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public async Task<GetDestinationSecretsResponse> GetAsync(string destinationId, string correlationId, CancellationToken cancellationToken) =>
        await new AgentGateway.AgentGatewayClient(channel).GetDestinationSecretsAsync(
            new GetDestinationSecretsRequest { DestinationId = destinationId, CorrelationId = correlationId },
            deadline: DateTime.UtcNow.Add(Timeout),
            cancellationToken: cancellationToken);
}
