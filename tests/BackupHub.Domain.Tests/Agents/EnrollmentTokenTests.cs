using BackupHub.Domain.Agents;

namespace BackupHub.Domain.Tests.Agents;

public sealed class EnrollmentTokenTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);
    private static readonly string Hash = new('a', EnrollmentToken.HashLength);

    private static EnrollmentToken NewToken(TimeSpan? lifetime = null) =>
        EnrollmentToken.Create(Guid.NewGuid(), Hash, "  VPS stacks ", Guid.NewGuid(), Now, lifetime ?? TimeSpan.FromMinutes(60));

    [Fact]
    public void Create_SetsTheExpiryAndTrimsTheLabel()
    {
        var token = NewToken();

        token.ExpiresAt.Should().Be(Now.AddMinutes(60));
        token.Label.Should().Be("VPS stacks");
        token.StateAt(Now).Should().Be(EnrollmentTokenState.Usable);
    }

    [Fact]
    public void Create_RefusesAWrongHashANonPositiveLifetimeOrALongLabel()
    {
        var act1 = () => EnrollmentToken.Create(Guid.NewGuid(), "plain-token", null, Guid.NewGuid(), Now, TimeSpan.FromMinutes(1));
        var act2 = () => EnrollmentToken.Create(Guid.NewGuid(), Hash, null, Guid.NewGuid(), Now, TimeSpan.Zero);
        var act3 = () => EnrollmentToken.Create(Guid.NewGuid(), Hash, new string('x', EnrollmentToken.LabelMaxLength + 1), Guid.NewGuid(), Now, TimeSpan.FromMinutes(1));

        act1.Should().Throw<ArgumentException>();
        act2.Should().Throw<ArgumentOutOfRangeException>();
        act3.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Expired_AtTheExpiryInstant()
    {
        var token = NewToken(TimeSpan.FromMinutes(5));

        token.IsUsable(Now.AddMinutes(5).AddTicks(-1)).Should().BeTrue();
        token.StateAt(Now.AddMinutes(5)).Should().Be(EnrollmentTokenState.Expired);
    }

    [Fact]
    public void Consume_RecordsTheAgent()
    {
        var token = NewToken();
        var agentId = Guid.NewGuid();

        token.Consume(agentId, Now.AddMinutes(1));

        token.ConsumedAt.Should().Be(Now.AddMinutes(1));
        token.ConsumedByAgentId.Should().Be(agentId);
        token.StateAt(Now.AddMinutes(2)).Should().Be(EnrollmentTokenState.Consumed);
    }

    [Fact]
    public void Consume_IsRefusedTwiceOrAfterExpiry()
    {
        var used = NewToken();
        used.Consume(Guid.NewGuid(), Now);
        var expired = NewToken(TimeSpan.FromMinutes(1));

        var twice = () => used.Consume(Guid.NewGuid(), Now);
        var late = () => expired.Consume(Guid.NewGuid(), Now.AddMinutes(1));

        twice.Should().Throw<InvalidOperationException>();
        late.Should().Throw<InvalidOperationException>();
        expired.ConsumedAt.Should().BeNull();
    }
}
