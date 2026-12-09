using BackupHub.Server.Agents;

namespace BackupHub.Server.IntegrationTests;

/// <summary>
/// Phase 03, sub-step 03b: the audit of the file browser is aggregated, one entry per minute per user, agent, directory
/// and outcome, with bounded memory and nothing dropped when the bound is reached.
/// </summary>
public sealed class DirectoryBrowseAuditThrottleTests
{
    private readonly ManualTimeProvider _clock = new(new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero));
    private readonly DirectoryBrowseAuditThrottle _throttle;
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Guid _user = Guid.NewGuid();
    private readonly Guid _agent = Guid.NewGuid();

    public DirectoryBrowseAuditThrottleTests()
    {
        _throttle = new DirectoryBrowseAuditThrottle(_clock);
    }

    [Fact]
    public void SameKey_IsWrittenOncePerMinute()
    {
        _throttle.ShouldWrite(_tenant, _user, _agent, "/srv", true).Should().BeTrue();
        _clock.Advance(TimeSpan.FromSeconds(59));
        _throttle.ShouldWrite(_tenant, _user, _agent, "/srv", true).Should().BeFalse("next pages and refreshes within the minute");

        _clock.Advance(TimeSpan.FromSeconds(1));
        _throttle.ShouldWrite(_tenant, _user, _agent, "/srv", true).Should().BeTrue();
    }

    [Fact]
    public void EachPartOfTheKey_OpensItsOwnWindow()
    {
        _throttle.ShouldWrite(_tenant, _user, _agent, "/srv", true).Should().BeTrue();

        _throttle.ShouldWrite(_tenant, Guid.NewGuid(), _agent, "/srv", true).Should().BeTrue("another user");
        _throttle.ShouldWrite(_tenant, _user, Guid.NewGuid(), "/srv", true).Should().BeTrue("another agent");
        _throttle.ShouldWrite(_tenant, _user, _agent, "/srv/data", true).Should().BeTrue("another directory");
        _throttle.ShouldWrite(_tenant, _user, _agent, "/SRV", true).Should().BeTrue("paths are compared exactly");
        _throttle.ShouldWrite(_tenant, _user, _agent, "/srv", false).Should().BeTrue("a refusal is not hidden by a success");
        _throttle.ShouldWrite(Guid.NewGuid(), _user, _agent, "/srv", true).Should().BeTrue("another tenant");
        _throttle.ShouldWrite(_tenant, _user, _agent, string.Empty, true).Should().BeTrue("the list of roots");
    }

    [Fact]
    public void ExpiredKeys_ArePurged()
    {
        for (var i = 0; i < 100; i++)
        {
            _throttle.ShouldWrite(_tenant, _user, _agent, $"/srv/{i}", true);
        }

        _throttle.Count.Should().Be(100);
        _clock.Advance(DirectoryBrowseAuditThrottle.Window);
        _throttle.ShouldWrite(_tenant, _user, _agent, "/other", true);

        _throttle.Count.Should().Be(1);
    }

    [Fact]
    public void PastTheBound_EveryConsultationIsWritten_AndMemoryStaysBounded()
    {
        for (var i = 0; i < DirectoryBrowseAuditThrottle.MaxKeys; i++)
        {
            _throttle.ShouldWrite(_tenant, _user, _agent, $"/srv/{i}", true).Should().BeTrue();
        }

        _throttle.ShouldWrite(_tenant, _user, _agent, "/beyond", true).Should().BeTrue();
        _throttle.ShouldWrite(_tenant, _user, _agent, "/beyond", true).Should().BeTrue("not tracked: written rather than dropped");
        _throttle.ShouldWrite(_tenant, _user, _agent, "/srv/0", true).Should().BeFalse("tracked keys keep their window");
        _throttle.Count.Should().Be(DirectoryBrowseAuditThrottle.MaxKeys);
    }

    private sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
