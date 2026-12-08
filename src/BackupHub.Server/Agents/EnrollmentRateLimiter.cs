using System.Threading.RateLimiting;
using BackupHub.Infrastructure.Agents;
using Microsoft.Extensions.Options;

namespace BackupHub.Server.Agents;

/// <summary>Fixed window per client address on <c>Enroll</c> (SECURITY.md S3), answered as a gRPC status.</summary>
internal sealed class EnrollmentRateLimiter : IDisposable
{
    private readonly PartitionedRateLimiter<string> _limiter;

    public EnrollmentRateLimiter(IOptions<AgentsOptions> options)
    {
        var agents = options.Value;
        _limiter = PartitionedRateLimiter.Create<string, string>(address => RateLimitPartition.GetFixedWindowLimiter(address, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = agents.EnrollRateLimitPermitLimit,
            Window = agents.EnrollRateLimitWindow,
            QueueLimit = 0,
        }));
    }

    public bool TryAcquire(string address)
    {
        using var lease = _limiter.AttemptAcquire(address);
        return lease.IsAcquired;
    }

    public void Dispose() => _limiter.Dispose();
}
