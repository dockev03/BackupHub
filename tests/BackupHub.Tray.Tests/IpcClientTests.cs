using System.IO.Pipes;
using System.Reflection;
using System.Text;
using BackupHub.Agent.Ipc;
using BackupHub.Tray.Ipc;

namespace BackupHub.Tray.Tests;

public sealed class IpcClientTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task GetStatus_ReturnsTheStatusOfTheAgent()
    {
        var agent = new FakeAgent();

        var status = await new IpcClient(agent).GetStatusAsync(Ct);

        status.AgentVersion.Should().Be("1.4.2");
        status.ServerUrl.Should().Be("https://backup.example:9443");
    }

    [Fact]
    public async Task RunJobNow_SendsOnlyTheJobId_AndReturnsTheRun()
    {
        var agent = new FakeAgent();
        var jobId = Guid.NewGuid();

        var runId = await new IpcClient(agent).RunJobNowAsync(jobId, Ct);

        runId.Should().NotBeNull();
        agent.Requests.Should().ContainSingle().Which.Should().Be(new IpcRequest(IpcProtocol.Version, IpcRequestKinds.RunJobNow, jobId.ToString("D")));
    }

    [Fact]
    public async Task ARefusal_BecomesAnExceptionWithTheCodeOfTheContract()
    {
        var agent = new FakeAgent { Refusal = IpcErrors.Forbidden };
        var client = new IpcClient(agent);

        (await ((Func<Task>)(() => client.RunJobNowAsync(Guid.NewGuid(), Ct))).Should().ThrowAsync<IpcRefusedException>()).Which.Code.Should().Be(IpcErrors.Forbidden);
        (await ((Func<Task>)(() => client.CancelRunAsync(Ct))).Should().ThrowAsync<IpcRefusedException>()).Which.Code.Should().Be(IpcErrors.Forbidden);
    }

    [Fact]
    public async Task CancelRun_AsksToStopTheBackupInProgress()
    {
        var agent = new FakeAgent();

        await new IpcClient(agent).CancelRunAsync(Ct);

        agent.Requests.Should().ContainSingle().Which.Type.Should().Be(IpcRequestKinds.CancelRun);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(@"C:\ProgramData\logs")]
    public async Task GetLogPath_IsNullWhenNotAvailableOrForbidden(string? path)
    {
        var agent = new FakeAgent { LogPath = path };
        var client = new IpcClient(agent);

        (await client.GetLogPathAsync(Ct)).Should().Be(path);
        agent.Refusal = IpcErrors.Forbidden;
        (await client.GetLogPathAsync(Ct)).Should().BeNull();
    }

    [Fact]
    public async Task AnAgentThatDoesNotAnswer_IsUnreachable()
    {
        var agent = new FakeAgent { Up = false };

        await ((Func<Task>)(() => new IpcClient(agent).GetStatusAsync(Ct))).Should().ThrowAsync<AgentUnreachableException>();
    }

    [Fact]
    public async Task ASubscription_DeliversTheEvents_ThenEndsWhenTheAgentCloses()
    {
        var agent = new FakeAgent();
        await using var subscription = await new IpcClient(agent).SubscribeAsync(Ct);
        var started = new IpcEvent(IpcEventKind.Started, Guid.NewGuid(), Guid.NewGuid(), TestData.Now, null);

        agent.Publish(started);
        (await subscription.ReadAsync(Ct)).Should().Be(started);
        agent.DropSubscribers();
        (await subscription.ReadAsync(Ct)).Should().BeNull();
    }

    [Fact]
    public void TheClient_OffersTheFiveRequestsOfTheContractAndNothingElse()
    {
        var operations = typeof(IpcClient).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Select(m => m.Name).Order();

        operations.Should().Equal("CancelRunAsync", "GetLogPathAsync", "GetStatusAsync", "RunJobNowAsync", "SubscribeAsync");
    }

    [Fact]
    public async Task ALineLongerThanTheContractAllows_CutsTheConversation()
    {
        await using var connection = new LineConnection(new MemoryStream(Encoding.UTF8.GetBytes(new string('x', 200) + "\n")), maxLineBytes: 100);

        await ((Func<Task>)(async () => await connection.ReadLineAsync(Ct))).Should().ThrowAsync<AgentUnreachableException>();
    }

    [Fact]
    public async Task Lines_AreSplitAtTheTerminator_AndAHalfLineIsNotAMessage()
    {
        await using var connection = new LineConnection(new MemoryStream(Encoding.UTF8.GetBytes("one\r\ntwo\nhalf")));

        (await connection.ReadLineAsync(Ct)).Should().Be("one");
        (await connection.ReadLineAsync(Ct)).Should().Be("two");
        (await connection.ReadLineAsync(Ct)).Should().BeNull();
    }

    [Fact]
    public async Task OverARealPipe_TheClientTalksToAServer()
    {
        var name = "bh-tray-test-" + Guid.NewGuid().ToString("N");
        await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var serving = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync(Ct);
            using var reader = new StreamReader(server, Encoding.UTF8, leaveOpen: true);
            var request = IpcJson.TryParseRequest((await reader.ReadLineAsync(Ct))!);
            request!.Type.Should().Be(IpcRequestKinds.GetStatus);
            var answer = IpcJson.Serialize(new IpcResponse { Ok = true, Status = TestData.Status() }) + "\n";
            await server.WriteAsync(Encoding.UTF8.GetBytes(answer), Ct);
            await server.FlushAsync(Ct);
        }, Ct);

        var status = await new IpcClient(new NamedPipeTransport(name, TimeSpan.FromSeconds(5))).GetStatusAsync(Ct);

        status.Jobs.Should().HaveCount(1);
        await serving;
    }

    [Fact]
    public async Task OverARealPipe_NoServerMeansUnreachable()
    {
        var transport = new NamedPipeTransport("bh-tray-absent-" + Guid.NewGuid().ToString("N"), TimeSpan.FromMilliseconds(200));

        await ((Func<Task>)(() => new IpcClient(transport).GetStatusAsync(Ct))).Should().ThrowAsync<AgentUnreachableException>();
    }
}
