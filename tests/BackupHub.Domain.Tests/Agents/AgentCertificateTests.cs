using BackupHub.Domain.Agents;

namespace BackupHub.Domain.Tests.Agents;

public sealed class AgentCertificateTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);

    private static AgentCertificate Issue(DateTimeOffset notBefore, TimeSpan lifetime) =>
        AgentCertificate.Create(Guid.NewGuid(), Guid.NewGuid(), new string('a', AgentCertificate.ThumbprintLength), "01", notBefore, notBefore + lifetime);

    [Fact]
    public void Revoke_KeepsTheFirstDate()
    {
        var certificate = Issue(Now, TimeSpan.FromDays(90));

        certificate.Revoke(Now.AddHours(1));
        certificate.Revoke(Now.AddHours(2));

        certificate.RevokedAt.Should().Be(Now.AddHours(1));
        certificate.IsRevoked.Should().BeTrue();
    }

    [Fact]
    public void NewCertificate_IsNotRevoked()
    {
        Issue(Now, TimeSpan.FromDays(90)).IsRevoked.Should().BeFalse();
    }

    [Theory]
    [InlineData(59, false)]
    [InlineData(60, false)]
    [InlineData(61, true)]
    [InlineData(95, true)]
    public void IsRenewalDue_WhenLessThanTheWindowRemains(int daysLater, bool expected)
    {
        var certificate = Issue(Now, TimeSpan.FromDays(90));

        certificate.IsRenewalDue(Now.AddDays(daysLater), TimeSpan.FromDays(30)).Should().Be(expected);
    }
}
