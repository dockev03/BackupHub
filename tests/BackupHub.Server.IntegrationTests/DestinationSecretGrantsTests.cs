using BackupHub.Application.Agents;
using BackupHub.Infrastructure.Agents;
using Microsoft.Extensions.Options;

namespace BackupHub.Server.IntegrationTests;

/// <summary>
/// Phase 04, sub-step 04a-2: the right of an agent to a destination's secrets (<see cref="IAgentSecretGrants"/>) exists
/// only while a <c>TestDestination</c> sent to that agent for that destination waits for its answer, and serves once.
/// </summary>
public sealed class DestinationSecretGrantsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _agentId = Guid.NewGuid();
    private readonly Guid _destinationId = Guid.NewGuid();

    private static ConnectedAgents Registry(TimeSpan? testTimeout = null) => new(
        TimeProvider.System,
        new AgentEventHub(),
        Options.Create(new AgentsOptions { CommandTimeout = TimeSpan.FromMilliseconds(200), DestinationTestTimeout = testTimeout ?? TimeSpan.FromSeconds(10) }));

    private static async Task<OutgoingAgentRequest> NextRequestAsync(IAgentConnection connection)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        return await connection.Outbox.ReadAsync(timeout.Token);
    }

    private static readonly AgentReply Ack = new(AgentReplyStatus.Ok, Acknowledged: true);

    [Fact]
    public async Task AWaitingTest_GrantsTheSecretsOnce()
    {
        var agents = Registry();
        using var connection = agents.Register(_agentId, _tenantId);
        var pending = agents.TestDestinationAsync(_tenantId, _agentId, new TestDestinationRequest(_destinationId), Ct);
        var outgoing = await NextRequestAsync(connection);

        outgoing.Request.Should().Be(new TestDestinationRequest(_destinationId));
        agents.TryConsumeDestinationGrant(_agentId, outgoing.CorrelationId, _destinationId).Should().BeTrue();
        agents.TryConsumeDestinationGrant(_agentId, outgoing.CorrelationId, _destinationId).Should().BeFalse("a grant serves once");

        connection.TryComplete(outgoing.CorrelationId, Ack).Should().BeTrue();
        (await pending).Reply!.Acknowledged.Should().BeTrue();
    }

    [Fact]
    public async Task AnotherDestination_AnotherAgent_OrAnotherRequest_IsRefused()
    {
        var agents = Registry();
        var otherAgent = Guid.NewGuid();
        using var connection = agents.Register(_agentId, _tenantId);
        using var other = agents.Register(otherAgent, _tenantId);
        var test = agents.TestDestinationAsync(_tenantId, _agentId, new TestDestinationRequest(_destinationId), Ct);
        var browse = agents.ListDirectoryAsync(_tenantId, _agentId, new ListDirectoryRequest("/srv", string.Empty), Ct);
        var testRequest = await NextRequestAsync(connection);
        var browseRequest = await NextRequestAsync(connection);

        agents.TryConsumeDestinationGrant(_agentId, testRequest.CorrelationId, Guid.NewGuid()).Should().BeFalse();
        agents.TryConsumeDestinationGrant(otherAgent, testRequest.CorrelationId, _destinationId).Should().BeFalse();
        agents.TryConsumeDestinationGrant(_agentId, browseRequest.CorrelationId, _destinationId).Should().BeFalse();
        agents.TryConsumeDestinationGrant(_agentId, "unknown", _destinationId).Should().BeFalse();
        agents.TryConsumeDestinationGrant(_agentId, testRequest.CorrelationId, _destinationId).Should().BeTrue("still unused");

        connection.TryComplete(testRequest.CorrelationId, Ack);
        connection.TryComplete(browseRequest.CorrelationId, new AgentReply(AgentReplyStatus.Ok, new DirectoryListing("/srv", [], null)));
        await Task.WhenAll(test, browse);
    }

    [Fact]
    public async Task TheGrant_EndsWithTheAnswer_TheTimeout_OrTheStream()
    {
        var agents = Registry(TimeSpan.FromMilliseconds(300));

        // Answered.
        using (var connection = agents.Register(_agentId, _tenantId))
        {
            var pending = agents.TestDestinationAsync(_tenantId, _agentId, new TestDestinationRequest(_destinationId), Ct);
            var outgoing = await NextRequestAsync(connection);
            connection.TryComplete(outgoing.CorrelationId, Ack);
            await pending;
            agents.TryConsumeDestinationGrant(_agentId, outgoing.CorrelationId, _destinationId).Should().BeFalse("answered");

            // Timed out.
            var late = agents.TestDestinationAsync(_tenantId, _agentId, new TestDestinationRequest(_destinationId), Ct);
            var lateRequest = await NextRequestAsync(connection);
            (await late).Failure.Should().Be(AgentCommandFailure.TimedOut);
            agents.TryConsumeDestinationGrant(_agentId, lateRequest.CorrelationId, _destinationId).Should().BeFalse("timed out");
        }

        // Stream ended while the test waits.
        var connection2 = agents.Register(_agentId, _tenantId);
        var waiting = agents.TestDestinationAsync(_tenantId, _agentId, new TestDestinationRequest(_destinationId), Ct);
        var request = await NextRequestAsync(connection2);
        connection2.Dispose();
        (await waiting).Failure.Should().Be(AgentCommandFailure.Disconnected);
        agents.TryConsumeDestinationGrant(_agentId, request.CorrelationId, _destinationId).Should().BeFalse("the stream ended");
    }

    [Fact]
    public async Task TheTest_WaitsTheDestinationTestTimeout_NotTheCommandTimeout()
    {
        var agents = Registry(TimeSpan.FromSeconds(2));
        using var connection = agents.Register(_agentId, _tenantId);
        var pending = agents.TestDestinationAsync(_tenantId, _agentId, new TestDestinationRequest(_destinationId), Ct);
        var outgoing = await NextRequestAsync(connection);

        // Longer than CommandTimeout (200 ms), shorter than DestinationTestTimeout (2 s).
        await Task.Delay(TimeSpan.FromMilliseconds(600), Ct);
        connection.TryComplete(outgoing.CorrelationId, Ack).Should().BeTrue();

        (await pending).Failure.Should().Be(AgentCommandFailure.None);
    }

    [Theory]
    [InlineData(AgentReplyStatus.Ok, false, true)]
    [InlineData(AgentReplyStatus.Ok, true, false)]
    [InlineData(AgentReplyStatus.Destination, false, false)]
    public void ADestinationStatus_OrAnAck_AnswersATestOnly(AgentReplyStatus status, bool acknowledged, bool answersAListing)
    {
        var reply = status == AgentReplyStatus.Ok && !acknowledged
            ? new AgentReply(status, new DirectoryListing("/srv", [], null))
            : new AgentReply(status, Acknowledged: acknowledged);

        reply.Answers(new ListDirectoryRequest("/srv", string.Empty)).Should().Be(answersAListing);
        reply.Answers(new TestDestinationRequest(Guid.NewGuid())).Should().Be(!answersAListing);
    }

    [Fact]
    public void AnOverlongMessage_IsAnUnreadableAnswer()
    {
        new AgentReply(AgentReplyStatus.Destination, Message: new string('x', AgentReply.MessageMaxLength + 1))
            .Answers(new TestDestinationRequest(Guid.NewGuid())).Should().BeFalse();
    }

    [Theory]
    [InlineData("https://www.googleapis.com/auth/drive.file", "drive.file")]
    [InlineData("https://www.googleapis.com/auth/drive", "drive")]
    [InlineData("drive", "drive")]
    public void TheGoogleScope_IsGivenToRcloneWithoutItsPrefix(string oauthScope, string rcloneScope)
    {
        BackupHub.Infrastructure.Destinations.RcloneRemotes.RcloneDriveScope(oauthScope).Should().Be(rcloneScope);
    }
}
