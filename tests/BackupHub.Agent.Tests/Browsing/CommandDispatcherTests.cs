using BackupHub.Agent.Browsing;
using BackupHub.Contracts.V1;
using Google.Protobuf;
using Microsoft.Extensions.Logging.Abstractions;

namespace BackupHub.Agent.Tests.Browsing;

/// <summary>Phase 03, sub-step 03a: the agent answers ListDirectory and refuses any other command.</summary>
public sealed class CommandDispatcherTests : IDisposable
{
    private readonly BrowsingTree _tree = new();
    private readonly CommandDispatcher _dispatcher;

    public CommandDispatcherTests()
    {
        _dispatcher = new CommandDispatcher(_tree.Lister(), NullLogger<CommandDispatcher>.Instance);
    }

    public void Dispose()
    {
        _dispatcher.Dispose();
        _tree.Dispose();
    }

    private Task<CommandResponse?> Handle(ServerMessage message) => _dispatcher.HandleAsync(message, TestContext.Current.CancellationToken);

    private static ServerMessage ListDirectory(string path, string correlationId = "req-1") => new()
    {
        CorrelationId = correlationId,
        ListDirectory = new ListDirectory { Path = path },
    };

    [Fact]
    public async Task ListDirectory_IsAnsweredWithTheSameCorrelationId()
    {
        _tree.FileAt("x", "root", "a.txt");

        var response = await Handle(ListDirectory(_tree.Root));

        response!.CorrelationId.Should().Be("req-1");
        response.Status.Should().Be(ResponseStatus.Ok);
        response.Directory.Entries.Select(e => e.Name).Should().Equal("a.txt");
    }

    [Fact]
    public async Task APathOutsideTheRoots_IsAnsweredForbidden_WithoutListing()
    {
        var response = await Handle(ListDirectory(_tree.Outside));

        response!.Status.Should().Be(ResponseStatus.ErrorForbiddenPath);
        response.ResultCase.Should().Be(CommandResponse.ResultOneofCase.None);
        response.Message.Should().NotContain(_tree.Outside);
    }

    [Fact]
    public async Task AnInvalidPath_IsAnsweredInvalid()
    {
        var response = await Handle(ListDirectory("relative"));

        response!.Status.Should().Be(ResponseStatus.ErrorInvalid);
    }

    [Fact]
    public async Task AMessageWithoutCommand_IsUnsupported()
    {
        var response = await Handle(new ServerMessage { CorrelationId = "req-2" });

        response!.Status.Should().Be(ResponseStatus.ErrorUnsupported);
        response.CorrelationId.Should().Be("req-2");
    }

    [Fact]
    public async Task ACommandOfANewerProtocol_IsUnsupported()
    {
        // correlation_id = "req-3", then an unknown field 99 (length-delimited) standing for a future command.
        var bytes = new ServerMessage { CorrelationId = "req-3" }.ToByteArray()
            .Concat(new byte[] { 0x9A, 0x06, 0x02, 0x08, 0x01 })
            .ToArray();
        var message = ServerMessage.Parser.ParseFrom(bytes);

        var response = await Handle(message);

        response!.Status.Should().Be(ResponseStatus.ErrorUnsupported);
    }

    [Fact]
    public async Task Welcome_CallsForNoAnswer()
    {
        (await Handle(new ServerMessage { Welcome = new Welcome() })).Should().BeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("an-identifier-longer-than-sixty-four-characters-is-not-a-correlation-id")]
    public async Task ACommandWithoutValidCorrelationId_IsIgnored(string correlationId)
    {
        (await Handle(ListDirectory(_tree.Root, correlationId))).Should().BeNull();
    }
}
