using BackupHub.Spike.Client;

namespace Spike.Tests;

public sealed class ReconnectionTests(SpikeFixture fixture) : IClassFixture<SpikeFixture>
{
    private static readonly ResilientAgentConnectionOptions FastOptions = new()
    {
        HeartbeatInterval = TimeSpan.FromMilliseconds(100),
        InitialBackoff = TimeSpan.FromMilliseconds(100),
        MaxBackoff = TimeSpan.FromMilliseconds(500),
    };

    [Fact]
    public async Task Stream_SurvivesNetworkCut_AndReconnects()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var proxy = new ChaosTcpProxy(fixture.EndPoint);
        using var cert = fixture.Ca.IssueClientCertificate("agent-reconnect");
        using var channel = SpikeChannelFactory.Create(new Uri($"https://localhost:{proxy.Port}"), fixture.Ca.RootCertificate, cert);
        var connection = new ResilientAgentConnection(channel, FastOptions);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var run = connection.RunAsync(cts.Token);

        await WaitUntil(() => connection.Sessions == 1 && connection.FramesReceived >= 3, ct);

        // Network down: live connections are reset and new ones refused for a while.
        proxy.Blocked = true;
        proxy.DropAll();
        await WaitUntil(() => connection.TransportFailures >= 1, ct);
        await Task.Delay(TimeSpan.FromMilliseconds(800), ct);
        var framesWhileDown = connection.FramesReceived;
        connection.Sessions.Should().Be(1, "no session can be opened while the network is down");

        // Network back: the client reconnects on its own and frames flow again.
        proxy.Blocked = false;
        await WaitUntil(() => connection.Sessions >= 2 && connection.FramesReceived >= framesWhileDown + 3, ct);

        await cts.CancelAsync();
        await run;
        connection.TransportFailures.Should().BeGreaterThanOrEqualTo(1);
    }

    [Fact]
    public async Task Stream_SurvivesServerSideReset_Repeatedly()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var proxy = new ChaosTcpProxy(fixture.EndPoint);
        using var cert = fixture.Ca.IssueClientCertificate("agent-flappy");
        using var channel = SpikeChannelFactory.Create(new Uri($"https://localhost:{proxy.Port}"), fixture.Ca.RootCertificate, cert);
        var connection = new ResilientAgentConnection(channel, FastOptions);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var run = connection.RunAsync(cts.Token);

        for (var cut = 1; cut <= 3; cut++)
        {
            var expected = cut;
            await WaitUntil(() => connection.Sessions >= expected, ct);
            proxy.DropAll();
        }

        await WaitUntil(() => connection.Sessions >= 4, ct);
        await cts.CancelAsync();
        await run;
    }

    private static async Task WaitUntil(Func<bool> condition, CancellationToken ct, int timeoutSeconds = 20)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        while (!condition())
        {
            await Task.Delay(25, timeout.Token);
        }
    }
}
