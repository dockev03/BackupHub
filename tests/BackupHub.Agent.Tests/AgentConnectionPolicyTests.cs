using System.Net.Http;
using System.Security.Authentication;
using BackupHub.Agent.Connection;
using BackupHub.Contracts;
using BackupHub.Contracts.V1;
using Grpc.Core;

namespace BackupHub.Agent.Tests;

/// <summary>
/// Phase 02, sub-step 02b-1b: reconnection with an exponential backoff from 1 s to 60 s and a ±20 % jitter, only
/// UNAUTHENTICATED is fatal, the Welcome is checked before the agent relies on it (PROTOCOL.md).
/// </summary>
public sealed class AgentConnectionPolicyTests
{
    private static TimeSpan Seconds(double value) => TimeSpan.FromSeconds(value);

    [Fact]
    public void Backoff_DoublesFromOneSecondUpToSixtySeconds()
    {
        var backoff = new ReconnectBackoff(() => 0.5);

        var delays = Enumerable.Range(0, 9).Select(_ => backoff.NextDelay()).ToList();

        delays.Should().Equal(Seconds(1), Seconds(2), Seconds(4), Seconds(8), Seconds(16), Seconds(32), Seconds(60), Seconds(60), Seconds(60));
    }

    [Theory]
    [InlineData(0.0, 0.8)]
    [InlineData(1.0, 1.2)]
    [InlineData(0.25, 0.9)]
    public void Backoff_JitterStaysWithinTwentyPercent(double unit, double factor)
    {
        var first = new ReconnectBackoff(() => unit).NextDelay();

        first.TotalSeconds.Should().BeApproximately(factor, 1e-9);
    }

    [Fact]
    public void Backoff_WithRealRandomness_StaysWithinBounds()
    {
        var backoff = new ReconnectBackoff();
        for (var i = 0; i < 200; i++)
        {
            backoff.NextDelay().Should().BeGreaterThanOrEqualTo(Seconds(0.8)).And.BeLessThanOrEqualTo(Seconds(72));
        }
    }

    [Fact]
    public void Backoff_IsResetBySuccessfulConnection()
    {
        var backoff = new ReconnectBackoff(() => 0.5);
        backoff.NextDelay();
        backoff.NextDelay();
        backoff.NextDelay();

        backoff.Reset();

        backoff.NextDelay().Should().Be(Seconds(1));
    }

    [Fact]
    public void Backoff_MaximumDelay_KeepsTheFollowingAttemptsAtTheMaximum()
    {
        var backoff = new ReconnectBackoff(() => 0.5);

        backoff.NextMaximumDelay().Should().Be(Seconds(60));
        backoff.NextDelay().Should().Be(Seconds(60));
    }

    public static TheoryData<Exception, ConnectionOutcome> Failures => new()
    {
        { new RpcException(new Status(StatusCode.Unauthenticated, "refused")), ConnectionOutcome.Fatal },
        { new RpcException(new Status(StatusCode.FailedPrecondition, "protocol 2")), ConnectionOutcome.RetryAtMaximum },
        { new RpcException(new Status(StatusCode.Aborted, "replaced")), ConnectionOutcome.Retry },
        { new RpcException(new Status(StatusCode.Unavailable, "connection refused")), ConnectionOutcome.Retry },
        { new RpcException(new Status(StatusCode.DeadlineExceeded, string.Empty)), ConnectionOutcome.Retry },
        { new RpcException(new Status(StatusCode.Internal, "keepalive ping timed out")), ConnectionOutcome.Retry },
        { new RpcException(new Status(StatusCode.InvalidArgument, "bad hello")), ConnectionOutcome.Retry },
        { new RpcException(new Status(StatusCode.PermissionDenied, string.Empty)), ConnectionOutcome.Retry },
        { new HttpRequestException("network down"), ConnectionOutcome.Retry },
        { new IOException("reset by peer"), ConnectionOutcome.Retry },
        { new AuthenticationException("server not trusted"), ConnectionOutcome.Retry },
        { new TimeoutException("no welcome"), ConnectionOutcome.Retry },
        { new AgentProtocolException("bad welcome"), ConnectionOutcome.Retry },
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public void OnlyUnauthenticated_IsFatal(Exception failure, ConnectionOutcome expected)
    {
        ConnectionFailurePolicy.Classify(failure).Should().Be(expected);
    }

    [Fact]
    public void NormalEndOfStream_Reconnects()
    {
        ConnectionFailurePolicy.Classify(null).Should().Be(ConnectionOutcome.Retry);
    }

    private static readonly Guid AgentId = Guid.NewGuid();

    private static ServerMessage Welcome(string? agentId = null, uint version = AgentProtocol.Version, uint interval = 30, ulong window = 30 * 86400, string consoleUrl = "") => new()
    {
        Welcome = new Welcome
        {
            AgentId = agentId ?? AgentId.ToString(),
            ProtocolVersion = version,
            HeartbeatIntervalSeconds = interval,
            ServerTimeUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            CertificateRenewalWindowSeconds = window,
            ConsoleUrl = consoleUrl,
        },
    };

    [Fact]
    public void Welcome_GivesTheConsoleUrl()
    {
        var terms = WelcomeValidator.Validate(Welcome(consoleUrl: "https://backup.example:8443/"), AgentId);

        terms.ConsoleUrl.Should().Be(new Uri("https://backup.example:8443/"));
        terms.ConsoleUrlIgnored.Should().BeFalse();
    }

    [Fact]
    public void Welcome_WithoutConsoleUrl_GivesNone()
    {
        var terms = WelcomeValidator.Validate(Welcome(), AgentId);

        terms.ConsoleUrl.Should().BeNull("a server without BackupHub:PublicUrl, or an older one, sends nothing");
        terms.ConsoleUrlIgnored.Should().BeFalse();
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("file:///etc/passwd")]
    [InlineData("https://user:pw@backup.example/")]
    [InlineData("/relative")]
    [InlineData("not an address")]
    public void Welcome_WithAConsoleUrlTheTrayMayNotOpen_DropsIt_WithoutBreakingTheConnection(string consoleUrl)
    {
        var terms = WelcomeValidator.Validate(Welcome(consoleUrl: consoleUrl), AgentId);

        terms.ConsoleUrl.Should().BeNull();
        terms.ConsoleUrlIgnored.Should().BeTrue();
    }

    [Fact]
    public void Welcome_WithATooLongConsoleUrl_DropsIt()
    {
        var url = "https://backup.example/" + new string('a', ConsoleAddress.MaxLength);

        WelcomeValidator.Validate(Welcome(consoleUrl: url), AgentId).ConsoleUrl.Should().BeNull();
    }

    [Fact]
    public void Welcome_GivesTheHeartbeatInterval()
    {
        WelcomeValidator.Validate(Welcome(interval: 45), AgentId).Should().Be(new WelcomeTerms(Seconds(45), TimeSpan.FromDays(30)));
    }

    [Fact]
    public void Welcome_WithoutWindow_AsksNoRenewal()
    {
        WelcomeValidator.Validate(Welcome(window: 0), AgentId).RenewalWindow.Should().BeNull();
    }

    public static TheoryData<string> InvalidWelcomes => new()
    {
        "not-welcome", "other-agent", "not-a-guid", "version", "interval-low", "interval-high", "window-low", "window-high",
    };

    [Theory]
    [MemberData(nameof(InvalidWelcomes))]
    public void InvalidWelcome_IsAProtocolError(string invalidCase)
    {
        var message = invalidCase switch
        {
            "not-welcome" => new ServerMessage { CorrelationId = "x" },
            "other-agent" => Welcome(agentId: Guid.NewGuid().ToString()),
            "not-a-guid" => Welcome(agentId: "agent"),
            "version" => Welcome(version: AgentProtocol.Version + 1),
            "interval-low" => Welcome(interval: 4),
            "interval-high" => Welcome(interval: 601),
            "window-low" => Welcome(window: 59),
            "window-high" => Welcome(window: (366 * 86400)),
            _ => throw new ArgumentOutOfRangeException(nameof(invalidCase)),
        };

        var validate = () => WelcomeValidator.Validate(message, AgentId);

        validate.Should().Throw<AgentProtocolException>();
    }

    [Fact]
    public void Disks_AreTheVolumesHoldingTheGivenPaths()
    {
        var root = OperatingSystem.IsWindows() ? @"C:\" : "/";
        var data = Path.Combine(root, "data");
        var volumes = new[]
        {
            new MountedVolume(root, 1000, 400),
            new MountedVolume(data, 5000, 6000),
            new MountedVolume(Path.Combine(root, "dat"), 10, 1),
        };

        var disks = DiskUsageProbe.Select(
            [Path.Combine(data, "a"), Path.Combine(root, "etc"), data, Path.Combine(root, "database")],
            volumes);

        disks.Select(d => d.MountPoint).Should().Equal(data, root);
        disks[0].FreeBytes.Should().Be(5000, "free space is bounded by the total, as the server requires");
        disks[1].TotalBytes.Should().Be(1000);
        disks[1].FreeBytes.Should().Be(400);
    }

    [Fact]
    public void Disks_AreBoundedAsTheServerAccepts()
    {
        var root = OperatingSystem.IsWindows() ? @"C:\" : "/";
        var volumes = Enumerable.Range(0, 100).Select(i => new MountedVolume(Path.Combine(root, "v" + i), 10, 5)).ToList();

        var disks = DiskUsageProbe.Select(volumes.Select(v => v.MountPoint), volumes);

        disks.Should().HaveCount(DiskUsageProbe.MaxDisks);
    }
}

public sealed class RenewalScheduleTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Window = TimeSpan.FromDays(30);

    [Fact]
    public void WithinTheWindow_RenewsNow()
    {
        RenewalSchedule.DelayBeforeCheck(Now.AddDays(29), Window, Now).Should().Be(TimeSpan.Zero);
        RenewalSchedule.DelayBeforeCheck(Now.AddDays(-1), Window, Now).Should().Be(TimeSpan.Zero, "an expired certificate is due too");
    }

    [Fact]
    public void JustBeforeTheWindow_ChecksWhenItOpens()
    {
        RenewalSchedule.DelayBeforeCheck(Now.AddDays(30).AddMinutes(10), Window, Now).Should().Be(TimeSpan.FromMinutes(10));
    }

    [Fact]
    public void FarFromTheWindow_ChecksAgainWithinAnHour()
    {
        RenewalSchedule.DelayBeforeCheck(Now.AddDays(90), Window, Now).Should().Be(RenewalSchedule.MaxCheckInterval);
    }
}
