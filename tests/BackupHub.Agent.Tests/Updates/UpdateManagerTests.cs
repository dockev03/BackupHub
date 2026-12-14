using BackupHub.Agent.Browsing;
using BackupHub.Agent.Configuration;
using BackupHub.Agent.Enrollment;
using BackupHub.Agent.Jobs;
using BackupHub.Agent.Tools;
using BackupHub.Agent.Updates;
using BackupHub.Contracts.V1;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BackupHub.Agent.Tests.Updates;

/// <summary>
/// 10b-2 (F41, S11): the agent downloads the package on its own channel, checks it entirely, and hands it to the guard
/// only once everything fits; any refusal leaves the installed agent alone and frees the run slot.
/// </summary>
public sealed class UpdateManagerTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("bh-update-").FullName;
    private readonly MinisignTestKey _key = new();
    private readonly AgentOptions _options;
    private readonly JobEventOutbox _jobEvents = new(NullLogger<JobEventOutbox>.Instance);
    private readonly UpdateEventOutbox _events = new();
    private readonly RunCoordinator _runs;
    private readonly FakeSystemCommands _commands = new();
    private readonly string _executable;
    private readonly byte[] _currentBinary = UpdatePackages.Elf(100_000);

    public UpdateManagerTests()
    {
        _options = new AgentOptions { DataDirectory = Path.Combine(_directory, "data") };
        Directory.CreateDirectory(_options.DataDirectory);
        var options = Options.Create(_options);
        var tools = new ToolVersionDetector(options, NullLogger<ToolVersionDetector>.Instance);
        var guard = new PathGuard([_directory], BrowsingExclusions.Default(_options.DataDirectory));
        _runs = new RunCoordinator(
            new BackupExecutor(options, tools, guard, NullLogger<BackupExecutor>.Instance),
            new HookRunner(options, NullLogger<HookRunner>.Instance),
            _jobEvents,
            new JobLocalState(),
            TimeProvider.System,
            NullLogger<RunCoordinator>.Instance);
        _executable = Path.Combine(_directory, "install", "backuphub-agent");
        Directory.CreateDirectory(Path.GetDirectoryName(_executable)!);
        File.WriteAllBytes(_executable, _currentBinary);
    }

    private UpdateJournal Journal => new(_options.DataDirectory);

    private string ConfigPath => Path.Combine(_directory, "agent.json");

    public void Dispose()
    {
        _runs.Dispose();
        _jobEvents.Dispose();
        _events.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    private UpdateManager Manager(IUpdatePlatform? platform = null, bool noPlatform = false) => new(
        Options.Create(_options),
        new AgentConfigPath(ConfigPath),
        _runs,
        _events,
        noPlatform ? null : platform ?? new LinuxUpdatePlatform(_commands, UpdatePackages.Rid, "/usr/bin/systemctl", "/usr/bin/systemd-run"),
        new UpdatePackageVerifier(UpdateTrustAnchor.Parse(_key.PublicKey)),
        TimeProvider.System,
        NullLogger<UpdateManager>.Instance)
    {
        ExecutablePath = _executable,
        Product = UpdatePackages.Product,
    };

    private static UpdateRequest Request(UpdateAgent command) => UpdateRequest.TryCreate(command, out _)!;

    private IEnumerable<(UpdateState State, string Reason)> Events() => _events.Pending().Select(e => (e.State, e.Reason));

    [Fact]
    public async Task ValidPackage_IsCheckedCopied_AndHandedToTheGuard()
    {
        var package = UpdatePackages.Elf();
        var command = UpdatePackages.Command(_key, package);
        var source = new FakePackageSource(package);
        var manager = Manager();

        manager.TryStart(Request(command), source).Should().Be(UpdateStart.Started);
        await manager.Completion;

        Events().Should().Equal((UpdateState.Downloading, ""), (UpdateState.Installing, ""));
        _events.Pending().Should().OnlyContain(e => e.UpdateId == command.UpdateId && e.Version == AgentInfoFactory.AgentVersion());
        source.Requested.Should().Equal(Guid.Parse(command.UpdateId));
        var record = Journal.Read()!;
        record.Phase.Should().Be(UpdatePhase.Installing);
        record.UpdateId.Should().Be(Guid.Parse(command.UpdateId));
        record.FromVersion.Should().Be(AgentInfoFactory.AgentVersion());
        record.ToVersion.Should().Be(UpdatePackages.Version);
        record.TargetPath.Should().Be(_executable);
        record.ServiceName.Should().Be(UpdatePackages.Product);
        record.RollbackAfterMinutes.Should().Be(10);
        File.ReadAllBytes(record.PackagePath).Should().Equal(package);
        File.ReadAllBytes(record.GuardPath).Should().Equal(_currentBinary, "the guard is the previous version, put back on a rollback");
        record.GuardPath.Should().StartWith(Journal.WorkDirectory);
        File.ReadAllBytes(_executable).Should().Equal(_currentBinary, "the guard installs, not the service");
        _commands.Calls.Should().ContainSingle().Which.Should().Be(
            $"systemd-run --unit backuphub-agent-update-{record.UpdateId.ToString("N")[..12]} --collect --quiet -- {record.GuardPath} update-guard --config {ConfigPath}");
        _runs.TryHold().Should().BeNull("nothing starts until the guard restarts the service");
    }

    [Fact]
    public void RemoteUpdatesDisabledLocally_AreRefused_BeforeAnyDownload()
    {
        _options.Updates.AllowRemoteUpdate = false;
        var package = UpdatePackages.Elf();
        var source = new FakePackageSource(package);

        Manager().TryStart(Request(UpdatePackages.Command(_key, package)), source).Should().Be(UpdateStart.Disabled);

        source.Requested.Should().BeEmpty();
        _events.Pending().Should().BeEmpty();
    }

    [Fact]
    public void PlatformWithoutRemoteUpdates_IsRefused()
    {
        var package = UpdatePackages.Elf();
        Manager(noPlatform: true).TryStart(Request(UpdatePackages.Command(_key, package)), new FakePackageSource(package)).Should().Be(UpdateStart.Unsupported);
    }

    [Fact]
    public void RunInProgress_RefusesTheUpdate_AsBusy()
    {
        using var hold = _runs.TryHold();
        var package = UpdatePackages.Elf();
        var source = new FakePackageSource(package);

        Manager().TryStart(Request(UpdatePackages.Command(_key, package)), source).Should().Be(UpdateStart.Busy);

        source.Requested.Should().BeEmpty();
    }

    [Fact]
    public void UpdateBeingInstalled_RefusesAnother_AsBusy()
    {
        Journal.Write(Record(UpdatePhase.Installing, "1.0.0"));
        var package = UpdatePackages.Elf();

        Manager().TryStart(Request(UpdatePackages.Command(_key, package)), new FakePackageSource(package)).Should().Be(UpdateStart.Busy);
    }

    public static TheoryData<string, UpdateState, string> Refusals() => new()
    {
        { "otherKey", UpdateState.Rejected, "unknown_key" },
        { "otherPlatform", UpdateState.Rejected, "wrong_platform" },
        { "otherProduct", UpdateState.Rejected, "wrong_product" },
        { "notNewer", UpdateState.Rejected, "not_newer" },
        { "checksum", UpdateState.Rejected, "checksum_mismatch" },
        { "larger", UpdateState.Rejected, "size_mismatch" },
        { "smaller", UpdateState.Rejected, "size_mismatch" },
        { "notElf", UpdateState.Rejected, "unexpected_format" },
        { "announcedVersion", UpdateState.Rejected, "version_mismatch" },
        { "download", UpdateState.Failed, "download_failed" },
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task PackageThatDoesNotFit_IsRefused_AndNothingIsInstalled(string case_, UpdateState state, string reason)
    {
        var package = UpdatePackages.Elf();
        var command = UpdatePackages.Command(_key, package);
        var served = package;
        switch (case_)
        {
            case "otherKey": command.Signature = new MinisignTestKey().Sign(package, $"product={UpdatePackages.Product} version={UpdatePackages.Version} rid={UpdatePackages.Rid}"); break;
            case "otherPlatform": command.Signature = _key.Sign(package, $"product={UpdatePackages.Product} version={UpdatePackages.Version} rid=win-x64"); break;
            case "otherProduct": command.Signature = _key.Sign(package, $"product=other-agent version={UpdatePackages.Version} rid={UpdatePackages.Rid}"); break;
            case "notNewer": command = UpdatePackages.Command(_key, package, version: "0.0.1"); break;
            case "checksum": command.Sha256 = new string('0', 64); break;
            case "larger": served = [.. package, 1]; break;
            case "smaller": served = package[..^1]; break;
            case "notElf":
                package = [.. "MZ"u8, .. package[2..]];
                command = UpdatePackages.Command(_key, package);
                served = package;
                break;
            case "announcedVersion": command.Version = "998.0.0"; break;
        }

        var source = new FakePackageSource(served) { Failure = case_ == "download" ? StatusCode.PermissionDenied : null };
        var manager = Manager();

        manager.TryStart(Request(command), source).Should().Be(UpdateStart.Started);
        await manager.Completion;

        Events().Should().Equal((UpdateState.Downloading, ""), (state, reason));
        _commands.Calls.Should().BeEmpty("the guard never starts");
        Journal.Read().Should().BeNull();
        Directory.Exists(Journal.WorkDirectory).Should().BeFalse("the refused package is deleted");
        File.ReadAllBytes(_executable).Should().Equal(_currentBinary);
        using var hold = _runs.TryHold();
        hold.Should().NotBeNull("the run slot is free again");
    }

    [Fact]
    public async Task GuardThatDoesNotStart_FailsTheUpdate_AndFreesTheAgent()
    {
        _commands.Answer = (_, _) => 1;
        var package = UpdatePackages.Elf();
        var manager = Manager();

        manager.TryStart(Request(UpdatePackages.Command(_key, package)), new FakePackageSource(package)).Should().Be(UpdateStart.Started);
        await manager.Completion;

        Events().Should().Equal((UpdateState.Downloading, ""), (UpdateState.Installing, ""), (UpdateState.Failed, "guard_failed"));
        Journal.Read()!.Phase.Should().NotBe(UpdatePhase.Installing);
        using (var hold = _runs.TryHold())
        {
            hold.Should().NotBeNull();
        }

        _commands.Answer = (_, _) => 0;
        manager.TryStart(Request(UpdatePackages.Command(_key, package)), new FakePackageSource(package)).Should().Be(UpdateStart.Started, "a later update may run");
        await manager.Completion;
    }

    [Fact]
    public void NewVersionConnected_CommitsTheUpdate_AndReportsItOnce()
    {
        var record = Record(UpdatePhase.Installing, AgentInfoFactory.AgentVersion());
        Journal.Write(record);
        Directory.CreateDirectory(Journal.WorkDirectory);
        var manager = Manager();

        manager.OnConnected();
        manager.OnConnected();

        Journal.Read()!.Phase.Should().Be(UpdatePhase.Committed);
        Events().Should().Equal((UpdateState.Committed, ""));
        _events.Pending().Single().UpdateId.Should().Be(record.UpdateId.ToString("D"));
        Directory.Exists(Journal.WorkDirectory).Should().BeFalse();
    }

    [Fact]
    public void PreviousVersionConnected_WhileTheGuardWaits_ChangesNothing()
    {
        Journal.Write(Record(UpdatePhase.Installing, "999.9.9"));

        Manager().OnConnected();

        Journal.Read()!.Phase.Should().Be(UpdatePhase.Installing, "only the guard decides a rollback");
        _events.Pending().Should().BeEmpty();
    }

    [Fact]
    public void RolledBackUpdate_IsReportedOnce_WithItsReason()
    {
        Journal.Write(Record(UpdatePhase.RolledBack, "999.9.9") with { Reason = "no_reconnection" });
        var manager = Manager();

        manager.OnConnected();
        manager.OnConnected();

        Events().Should().Equal((UpdateState.RolledBack, "no_reconnection"));
        Journal.Read()!.Reported.Should().BeTrue();
    }

    [Fact]
    public async Task Startup_RemovesLeftovers_UnlessAnUpdateIsInstalling()
    {
        Directory.CreateDirectory(Journal.WorkDirectory);
        Journal.Write(Record(UpdatePhase.Installing, "999.9.9"));
        await Manager().StartAsync(TestContext.Current.CancellationToken);
        Directory.Exists(Journal.WorkDirectory).Should().BeTrue();

        Journal.Write(Record(UpdatePhase.Committed, "999.9.9"));
        await Manager().StartAsync(TestContext.Current.CancellationToken);
        Directory.Exists(Journal.WorkDirectory).Should().BeFalse();
    }

    private UpdateRecord Record(UpdatePhase phase, string toVersion) => new(
        Guid.NewGuid(), "1.0.0", toVersion, phase, string.Empty, Path.Combine(Journal.WorkDirectory, "package"), _executable,
        Path.Combine(Journal.WorkDirectory, "guard", "backuphub-agent"), UpdatePackages.Product, 10, DateTimeOffset.UtcNow, Reported: false);
}
