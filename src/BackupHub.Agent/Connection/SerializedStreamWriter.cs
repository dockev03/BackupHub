using BackupHub.Contracts.V1;
using Grpc.Core;

namespace BackupHub.Agent.Connection;

/// <summary>A gRPC stream accepts one write at a time: heartbeats and responses take turns.</summary>
public sealed class SerializedStreamWriter(IAsyncStreamWriter<AgentMessage> stream) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task WriteAsync(AgentMessage message, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await stream.WriteAsync(message, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();
}
