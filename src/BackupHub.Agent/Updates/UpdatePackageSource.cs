using BackupHub.Contracts.V1;
using Grpc.Core;
using Grpc.Net.Client;

namespace BackupHub.Agent.Updates;

/// <summary>The package was larger than announced: the download stops at once.</summary>
public sealed class UpdatePackageTooLargeException() : Exception("The package is larger than announced.");

/// <summary>Fetches the package of an update sent to this agent (<c>DownloadUpdate</c>, 10b-2).</summary>
public interface IUpdatePackageSource
{
    /// <exception cref="UpdatePackageTooLargeException">More than <paramref name="maxBytes"/> bytes came.</exception>
    /// <exception cref="RpcException">The server refused or the stream broke.</exception>
    Task<long> DownloadAsync(Guid updateId, Stream destination, long maxBytes, CancellationToken cancellationToken);
}

/// <summary>On the channel of the stream the command came from: same certificate, same server.</summary>
public sealed class GrpcUpdatePackageSource(GrpcChannel channel) : IUpdatePackageSource
{
    /// <summary>The whole download; a slow link still gets 512 MiB through.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(30);

    public async Task<long> DownloadAsync(Guid updateId, Stream destination, long maxBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(destination);
        using var call = new AgentGateway.AgentGatewayClient(channel).DownloadUpdate(
            new DownloadUpdateRequest { UpdateId = updateId.ToString("D") },
            deadline: DateTime.UtcNow.Add(Timeout),
            cancellationToken: cancellationToken);
        long total = 0;
        while (await call.ResponseStream.MoveNext(cancellationToken))
        {
            var data = call.ResponseStream.Current.Data;
            total += data.Length;
            if (total > maxBytes)
            {
                throw new UpdatePackageTooLargeException();
            }

            await destination.WriteAsync(data.Memory, cancellationToken);
        }

        return total;
    }
}
