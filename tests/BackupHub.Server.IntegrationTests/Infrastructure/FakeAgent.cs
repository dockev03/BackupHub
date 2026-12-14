using BackupHub.Agent.Enrollment;
using BackupHub.Contracts;
using BackupHub.Contracts.V1;
using Grpc.Core;

namespace BackupHub.Server.IntegrationTests.Infrastructure;

/// <summary>
/// A stand-in agent: opens <c>Connect</c>, then reads the server's requests and answers them by hand. The
/// <c>SyncSchedule</c> the server sends at connection and after each job change (05a-1) is acknowledged and skipped,
/// unless a test asks for it.
/// </summary>
public sealed class FakeAgent : IAsyncDisposable
{
    private readonly AgentChannelClient _client;
    private readonly AsyncDuplexStreamingCall<AgentMessage, ServerMessage> _call;

    private FakeAgent(AgentChannelClient client, AsyncDuplexStreamingCall<AgentMessage, ServerMessage> call)
    {
        _client = client;
        _call = call;
    }

    /// <summary>
    /// The schedule revision of an agent without any job (SHA-256 of nothing, 32 characters): announced in Hello, the
    /// server sends no <c>SyncSchedule</c>, so a test reading the raw stream sees only what it waits for.
    /// </summary>
    public const string NoJobsScheduleRevision = "e3b0c44298fc1c149afbf4c8996fb924";

    /// <summary>The last schedule acknowledged on the way to another request.</summary>
    public SyncSchedule? LastSchedule { get; private set; }

    /// <param name="agentVersion">The version announced in Hello; the running agent's by default.</param>
    public static async Task<FakeAgent> ConnectAsync(ServerFactory factory, EnrolledTestAgent agent, string scheduleRevision = "", string? agentVersion = null)
    {
        var client = agent.Connect(factory);
        var info = AgentInfoFactory.Create();
        if (agentVersion is not null)
        {
            info.AgentVersion = agentVersion;
        }

        var call = client.Gateway.Connect(cancellationToken: TestContext.Current.CancellationToken);
        await call.RequestStream.WriteAsync(new AgentMessage
        {
            Hello = new Hello
            {
                ProtocolVersion = AgentProtocol.Version,
                Info = info,
                AllowedRoots = { "/srv" },
                ScheduleRevision = scheduleRevision,
            },
        }, TestContext.Current.CancellationToken);
        (await call.ResponseStream.MoveNext(TestContext.Current.CancellationToken)).Should().BeTrue();
        call.ResponseStream.Current.PayloadCase.Should().Be(ServerMessage.PayloadOneofCase.Welcome);
        return new FakeAgent(client, call);
    }

    public async Task<ServerMessage> NextRequestAsync(ServerMessage.PayloadOneofCase expected = ServerMessage.PayloadOneofCase.ListDirectory)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        ServerMessage message;
        while (true)
        {
            (await _call.ResponseStream.MoveNext(timeout.Token)).Should().BeTrue();
            message = _call.ResponseStream.Current;
            if (message.PayloadCase != ServerMessage.PayloadOneofCase.SyncSchedule || expected == ServerMessage.PayloadOneofCase.SyncSchedule)
            {
                break;
            }

            await AcknowledgeAsync(message);
        }

        message.PayloadCase.Should().Be(expected);
        message.CorrelationId.Should().NotBeEmpty();
        return message;
    }

    /// <summary>Acknowledges a <c>SyncSchedule</c> as the agent does.</summary>
    public Task AcknowledgeAsync(ServerMessage schedule)
    {
        LastSchedule = schedule.SyncSchedule;
        return AnswerAsync(new CommandResponse { CorrelationId = schedule.CorrelationId, Status = ResponseStatus.Ok, Ack = new Ack() });
    }

    /// <summary>Waits briefly for a request that must not come. Ends the call: use it last.</summary>
    /// <param name="ignoreSchedules">Acknowledge and skip <c>SyncSchedule</c> messages meanwhile.</param>
    public async Task ShouldHaveReceivedNothingAsync(string because, bool ignoreSchedules = true)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        wait.CancelAfter(TimeSpan.FromMilliseconds(500));
        var received = false;
        try
        {
            while (await _call.ResponseStream.MoveNext(wait.Token))
            {
                if (!ignoreSchedules || _call.ResponseStream.Current.PayloadCase != ServerMessage.PayloadOneofCase.SyncSchedule)
                {
                    received = true;
                    break;
                }

                await AcknowledgeAsync(_call.ResponseStream.Current);
            }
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
