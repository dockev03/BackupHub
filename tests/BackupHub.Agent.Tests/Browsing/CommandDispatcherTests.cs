using BackupHub.Agent.Browsing;
using BackupHub.Agent.Configuration;
using BackupHub.Agent.Destinations;
using BackupHub.Agent.Docker;
using BackupHub.Agent.Jobs;
using BackupHub.Agent.Tools;
using BackupHub.Contracts.V1;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BackupHub.Agent.Tests.Browsing;

/// <summary>Phase 03, sub-step 03a, and 04a-2: the agent answers ListDirectory and TestDestination, and refuses any other command.</summary>
public sealed class CommandDispatcherTests : IDisposable
{
    private readonly BrowsingTree _tree = new();
    private readonly DestinationTester _tester;
    private readonly CommandDispatcher _dispatcher;
    private readonly RefusingSecrets _secrets = new();
    private readonly ScheduleState _schedule = new();
    private readonly JobEventOutbox _events = new(NullLogger<JobEventOutbox>.Instance);

    public CommandDispatcherTests()
    {
        // No rclone at this path: a test is answered without running anything.
        var options = Options.Create(new AgentOptions { RclonePath = Path.Combine(Path.GetTempPath(), $"no-rclone-{Guid.NewGuid():N}") });
        _tester = new DestinationTester(options, new ToolVersionDetector(options, NullLogger<ToolVersionDetector>.Instance), NullLogger<DestinationTester>.Instance);
        var executor = new BackupExecutor(options, new ToolVersionDetector(options, NullLogger<ToolVersionDetector>.Instance), _tree.Guard(), NullLogger<BackupExecutor>.Instance);
        var runs = new RunCoordinator(executor, new HookRunner(options, NullLogger<HookRunner>.Instance), _events, new JobLocalState(), TimeProvider.System, NullLogger<RunCoordinator>.Instance);
        var tools = new ToolVersionDetector(options, NullLogger<ToolVersionDetector>.Instance);
        var stats = new RepositoryStatsProbe(options, tools, runs, NullLogger<RepositoryStatsProbe>.Instance);
        _dispatcher = new CommandDispatcher(_tree.Lister(), _tester, runs, _schedule, stats, new DockerDiscoverer(options, new DockerCli(options), new DiscoveredContainers(), NullLogger<DockerDiscoverer>.Instance), NullLogger<CommandDispatcher>.Instance);
    }

    public void Dispose()
    {
        _dispatcher.Dispose();
        _events.Dispose();
        _tester.Dispose();
        _tree.Dispose();
    }

    private Task<CommandResponse?> Handle(ServerMessage message) => _dispatcher.HandleAsync(message, _secrets, new RefusingJobSecrets(), TestContext.Current.CancellationToken);

    private static ServerMessage ListDirectory(string path, string correlationId = "req-1") => new()
    {
        CorrelationId = correlationId,
        ListDirectory = new ListDirectory { Path = path },
    };

    /// <summary>10b-2: without an update manager (or a channel to download on), an update is refused before anything runs.</summary>
    [Fact]
    public async Task UpdateAgent_WithoutUpdates_IsUnsupported()
    {
        var response = await Handle(new ServerMessage
        {
            CorrelationId = "req-u",
            UpdateAgent = new UpdateAgent { UpdateId = Guid.NewGuid().ToString("D"), Version = "1.0.0", SizeBytes = 1, Sha256 = new string('a', 64), Signature = "x" },
        });

        response!.Status.Should().Be(ResponseStatus.ErrorUnsupported);
    }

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
    public async Task SyncSchedule_IsKept_AndAcknowledged()
    {
        var schedule = new SyncSchedule { Revision = new string('a', 32) };
        schedule.Jobs.Add(new JobDefinition { JobId = Guid.NewGuid().ToString(), Name = "Docs", Cron = "0 2 * * *", Timezone = "UTC" });

        var response = await Handle(new ServerMessage { CorrelationId = "sync-1", SyncSchedule = schedule });

        response!.CorrelationId.Should().Be("sync-1");
        response.Status.Should().Be(ResponseStatus.Ok);
        response.ResultCase.Should().Be(CommandResponse.ResultOneofCase.Ack);
        _schedule.Revision.Should().Be(schedule.Revision);
        _schedule.Jobs.Should().ContainSingle().Which.Name.Should().Be("Docs");
    }

    [Fact]
    public async Task AnInvalidSchedule_IsRefused_AndTheCurrentOneKept()
    {
        var bad = new SyncSchedule { Revision = "not-hex" };

        var response = await Handle(new ServerMessage { CorrelationId = "sync-2", SyncSchedule = bad });

        response!.Status.Should().Be(ResponseStatus.ErrorInvalid);
        _schedule.Revision.Should().BeEmpty();
    }

    /// <summary>07a-1: an agent built without the snapshot reader refuses the readings rather than failing.</summary>
    [Fact]
    public async Task TheSnapshotReadings_WithoutAReader_AreUnsupported()
    {
        var job = Guid.NewGuid().ToString();
        ServerMessage[] messages =
        [
            new() { CorrelationId = "snap-1", ListSnapshots = new ListSnapshots { JobId = job } },
            new() { CorrelationId = "snap-2", ListSnapshotDirectory = new ListSnapshotDirectory { JobId = job, SnapshotId = "d4e07ee9", Path = "/" } },
            new() { CorrelationId = "snap-3", DiffSnapshots = new DiffSnapshots { JobId = job, FromSnapshotId = "d4e07ee9", ToSnapshotId = "95c47de6" } },
        ];

        foreach (var message in messages)
        {
            var response = await Handle(message);
            response!.Status.Should().Be(ResponseStatus.ErrorUnsupported);
            response.CorrelationId.Should().Be(message.CorrelationId);
        }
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
    public async Task DiscoverDocker_WithTheIntegrationDisabled_IsRefused()
    {
        // 06a-2, acceptance criterion of phase 06: the default agent.json has docker.enabled = false.
        var response = await Handle(new ServerMessage { CorrelationId = "req-4", DiscoverDocker = new DiscoverDocker() });

        response!.Status.Should().Be(ResponseStatus.ErrorDisabled);
        response.CorrelationId.Should().Be("req-4");
        response.ResultCase.Should().Be(CommandResponse.ResultOneofCase.None);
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

    [Fact]
    public async Task TestDestination_IsRoutedToTheTester()
    {
        var response = await Handle(new ServerMessage
        {
            CorrelationId = "req-4",
            TestDestination = new TestDestination { DestinationId = "0193c6a4-0000-7000-8000-000000000001" },
        });

        response!.CorrelationId.Should().Be("req-4");
        response.Status.Should().Be(ResponseStatus.ErrorInternal);
        response.Message.Should().Contain("rclone");
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-guid")]
    [InlineData("{0193c6a4-0000-7000-8000-000000000001}")]
    [InlineData("--config=/tmp/x")]
    public async Task TestDestination_WithAnInvalidId_IsAnsweredInvalid(string destinationId)
    {
        var response = await Handle(new ServerMessage { CorrelationId = "req-5", TestDestination = new TestDestination { DestinationId = destinationId } });

        response!.Status.Should().Be(ResponseStatus.ErrorInvalid);
        _secrets.Calls.Should().Be(0);
    }

    private sealed class RefusingJobSecrets : IJobSecretsClient
    {
        public Task<GetJobSecretsResponse> GetAsync(Guid jobId, Guid runId, CancellationToken cancellationToken) =>
            Task.FromException<GetJobSecretsResponse>(new RpcException(new Status(StatusCode.PermissionDenied, "No.")));
    }

    private sealed class RefusingSecrets : IDestinationSecretsClient
    {
        public int Calls { get; private set; }

        public Task<GetDestinationSecretsResponse> GetAsync(string destinationId, string correlationId, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromException<GetDestinationSecretsResponse>(new RpcException(new Status(StatusCode.PermissionDenied, "No.")));
        }
    }
}
