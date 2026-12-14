using System.Security.Cryptography;
using BackupHub.Agent.Updates;
using BackupHub.Contracts.V1;
using Grpc.Core;

namespace BackupHub.Agent.Tests.Updates;

/// <summary>Records the system commands an update runs; answers 0 unless told otherwise.</summary>
internal sealed class FakeSystemCommands : ISystemCommands
{
    public List<string> Calls { get; } = [];

    public Func<string, IReadOnlyList<string>, int> Answer { get; set; } = (_, _) => 0;

    public Task<int> RunAsync(string executable, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
    {
        lock (Calls)
        {
            Calls.Add(Path.GetFileName(executable) + " " + string.Join(' ', arguments));
        }

        return Task.FromResult(Answer(executable, arguments));
    }
}

/// <summary>Serves a package like DownloadUpdate, in chunks of 1 MiB at most, or fails as told.</summary>
internal sealed class FakePackageSource(byte[] package) : IUpdatePackageSource
{
    public StatusCode? Failure { get; set; }

    public List<Guid> Requested { get; } = [];

    public async Task<long> DownloadAsync(Guid updateId, Stream destination, long maxBytes, CancellationToken cancellationToken)
    {
        Requested.Add(updateId);
        if (Failure is { } status)
        {
            throw new RpcException(new Status(status, "refused"));
        }

        long total = 0;
        foreach (var chunk in package.Chunk(1024 * 1024))
        {
            total += chunk.Length;
            if (total > maxBytes)
            {
                throw new UpdatePackageTooLargeException();
            }

            await destination.WriteAsync(chunk, cancellationToken);
        }

        return total;
    }
}

internal static class UpdatePackages
{
    public const string Product = "backuphub-agent";
    public const string Rid = "linux-x64";
    public const string Version = "999.0.0";

    /// <summary>The first bytes of an ELF executable, then noise.</summary>
    public static byte[] Elf(int size = 2_500_000) => [0x7F, (byte)'E', (byte)'L', (byte)'F', .. RandomNumberGenerator.GetBytes(size - 4)];

    public static UpdateAgent Command(MinisignTestKey key, byte[] package, string? comment = null, Guid? id = null, string version = Version) => new()
    {
        UpdateId = (id ?? Guid.NewGuid()).ToString("D"),
        Version = version,
        SizeBytes = (ulong)package.Length,
        Sha256 = Convert.ToHexStringLower(SHA256.HashData(package)),
        Signature = key.Sign(package, comment ?? $"product={Product} version={version} rid={Rid}"),
    };
}
