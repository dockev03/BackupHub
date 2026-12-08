using BackupHub.Server.Events;

namespace BackupHub.Server.IntegrationTests;

/// <summary>Open browser event streams per user are bounded; a closed stream frees its place.</summary>
public sealed class ServerEventsLimiterTests
{
    [Fact]
    public void Limit_IsPerUserAndReleasedOnDispose()
    {
        var limiter = new ServerEventsLimiter();
        var user = Guid.NewGuid();
        var first = limiter.TryAcquire(user, 2);
        var second = limiter.TryAcquire(user, 2);

        limiter.TryAcquire(user, 2).Should().BeNull();
        limiter.TryAcquire(Guid.NewGuid(), 2).Should().NotBeNull();

        first!.Dispose();
        first.Dispose();
        limiter.TryAcquire(user, 2).Should().NotBeNull();
        limiter.TryAcquire(user, 2).Should().BeNull();
        second.Should().NotBeNull();
    }
}
