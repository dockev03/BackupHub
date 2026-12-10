using BackupHub.Agent.Enrollment;
using BackupHub.Contracts;
using BackupHub.Contracts.V1;
using Grpc.Core;

namespace BackupHub.Server.IntegrationTests.Infrastructure;

/// <summary>A stand-in agent: opens <c>Connect</c>, then reads the server's requests and answers them by hand.</summary>
public sealed class FakeAgent : IAsyncDisposable
{
    private readonly AgentChannelClient _client;
    private readonly AsyncDuplexStreamingCall<AgentMessage, ServerMessage> _call;

    private FakeAgent(AgentChannelClient client, AsyncDuplexStreamingCall<AgentMessage, ServerMessage> call)
    {
        _client = client;
        _call = call;
    }

    public static async Task<FakeAgent> ConnectAsync(ServerFactory factory, EnrolledTestAgent agent)
    {
        var client = agent.Connect(factory);
        var call = client.Gateway.Connect(cancellationToken: TestContext.Current.CancellationToken);
        await call.RequestStream.WriteAsync(new AgentMessage
        {
            Hello = new Hello { ProtocolVersion = AgentProtocol.Version, Info = AgentInfoFactory.Create(), AllowedRoots = { "/srv" } },
        }, TestContext.Current.CancellationToken);
        (await call.ResponseStream.MoveNext(TestContext.Current.CancellationToken)).Should().BeTrue();
        call.ResponseStream.Current.PayloadCase.Should().Be(ServerMessage.PayloadOneofCase.Welcome);
        return new FakeAgent(client, call);
    }

    public async Task<ServerMessage> NextRequestAsync(ServerMessage.PayloadOneofCase expected = ServerMessage.PayloadOneofCase.ListDirectory)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        (await _call.ResponseStream.MoveNext(timeout.Token)).Should().BeTrue();
        var message = _call.ResponseStream.Current;
        message.PayloadCase.Should().Be(expected);
        message.CorrelationId.Should().NotBeEmpty();
        return message;
    }

    /// <summary>Waits briefly for a request that must not come. Ends the call: use it last.</summary>
    public async Task ShouldHaveReceivedNothingAsync(string because)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        wait.CancelAfter(TimeSpan.FromMilliseconds(500));
        var received = false;
        try
        {
            received = await _call.ResponseStream.MoveNext(wait.Token);
        }
        catch (RpcException e) when (e.StatusCode == StatusCode.Cancelled)
        {
        }
        catch (OperationCanceledException)
        {
        }

        received.Should().BeFalse(because);
    }

    /// <summary>The unary RPCs, on the same channel and certificate.</summary>
    public AgentGateway.AgentGatewayClient Gateway => _client.Gateway;

    public Task AnswerAsync(CommandResponse response) =>
        _call.RequestStream.WriteAsync(new AgentMessage { Response = response }, TestContext.Current.CancellationToken);

    /// <summary>Any message on the stream: job events, heartbeats.</summary>
    public Task SendAsync(AgentMessage message) =>
        _call.RequestStream.WriteAsync(message, TestContext.Current.CancellationToken);

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _call.RequestStream.CompleteAsync();
        }
        catch (Exception e) when (e is RpcException or InvalidOperationException)
        {
            // Already ended.
        }

        _call.Dispose();
        _client.Dispose();
    }
}
