using BackupHub.Agent.Updates;
using Microsoft.Extensions.Logging.Abstractions;

namespace BackupHub.Agent.Tests.Updates;

/// <summary>
/// 10b-2 (F41, S11): the guard installs the package and restarts the service; without a commit of the new version in
/// time, or when the installation fails, the previous executable goes back and the service restarts.
/// </summary>
public sealed class UpdateGuardTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("bh-guard-").FullName;
    private readonly FakeSystemCommands _commands = new();
    private readonly UpdateJournal _journal;
    private readonly UpdateRecord _record;
    private readonly byte[] _previous = UpdatePackages.Elf(50_000);
    private readonly byte[] _next = UpdatePackages.Elf(60_000);

    public UpdateGuardTests()
    {
        var data = Path.Combine(_directory, "data");
        Directory.CreateDirectory(data);
        _journal = new UpdateJournal(data);
        Directory.CreateDirectory(Path.Combine(_journal.WorkDirectory, "guard"));
        Directory.CreateDirectory(Path.Combine(_directory, "install"));
        _record = new UpdateRecord(
            Guid.NewGuid(), "1.0.0", "1.1.0", UpdatePhase.Installing, string.Empty,
            Path.Combine(_journal.WorkDirectory, "package"),
            Path.Combine(_directory, "install", "backuphub-agent"),
            Path.Combine(_journal.WorkDirectory, "guard", "backuphub-agent"),
            "backuphub-agent", 10, DateTimeOffset.UtcNow, Reported: false);
        File.WriteAllBytes(_record.PackagePath, _next);
        File.WriteAllBytes(_record.GuardPath, _previous);
        File.WriteAllBytes(_record.TargetPath, _previous);
        _journal.Write(_record);
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private UpdateGuard Guard(TimeProvider? time = null) => new(
        _journal,
        new LinuxUpdatePlatform(_commands, UpdatePackages.Rid, "/usr/bin/systemctl", "/usr/bin/systemd-run"),
        time ?? new SteppingTimeProvider(TimeSpan.FromSeconds(30)),
        NullLogger<UpdateGuard>.Instance)
    {
        PollInterval = TimeSpan.FromMilliseconds(1),
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task NewVersionThatCommits_IsKept()
    {
        _commands.Answer = (_, arguments) =>
        {
            if (arguments.Contains("restart"))
            {
                // The new version starts and connects.
                _journal.Write(_journal.Read()! with { Phase = UpdatePhase.Committed });
            }

            return 0;
        };

        (await Guard().RunAsync(Ct)).Should().Be(0);

        File.ReadAllBytes(_record.TargetPath).Should().Equal(_next);
        _journal.Read()!.Phase.Should().Be(UpdatePhase.Committed);
        _commands.Calls.Should().Equal("systemctl reset-failed backuphub-agent", "systemctl restart --no-block backuphub-agent");
        File.Exists(_record.TargetPath + ".new").Should().BeFalse();
    }

    [Fact]
    public async Task NewVersionThatNeverConnects_IsRolledBack_AfterTheDelay()
    {
        (await Guard().RunAsync(Ct)).Should().Be(0);

        File.ReadAllBytes(_record.TargetPath).Should().Equal(_previous);
        var record = _journal.Read()!;
        record.Phase.Should().Be(UpdatePhase.RolledBack);
        record.Reason.Should().Be("no_reconnection");
        record.Reported.Should().BeFalse("the previous version reports it once connected");
        _commands.Calls.Where(c => c.Contains("restart", StringComparison.Ordinal)).Should().HaveCount(2, "once for the new version, once for the previous one");
    }

    [Fact]
    public async Task InstallationThatFails_IsRolledBack_AtOnce()
    {
        File.Delete(_record.PackagePath);

        (await Guard().RunAsync(Ct)).Should().Be(0);

        File.ReadAllBytes(_record.TargetPath).Should().Equal(_previous);
        var record = _journal.Read()!;
        record.Phase.Should().Be(UpdatePhase.RolledBack);
        record.Reason.Should().Be("install_failed");
    }

    [Fact]
    public async Task RollbackThatFails_IsRecorded()
    {
        _commands.Answer = (_, arguments) => arguments.Contains("restart") && File.ReadAllBytes(_record.TargetPath).SequenceEqual(_previous) ? 1 : 0;

        (await Guard().RunAsync(Ct)).Should().Be(1);

        _journal.Read()!.Reason.Should().Be("rollback_failed");
    }

    [Fact]
    public async Task WithoutAnUpdateInstalling_TheGuardDoesNothing()
    {
        _journal.Write(_record with { Phase = UpdatePhase.Committed });

        (await Guard().RunAsync(Ct)).Should().Be(0);

        _commands.Calls.Should().BeEmpty();
        File.ReadAllBytes(_record.TargetPath).Should().Equal(_previous);
    }

    [Fact]
    public async Task TheGuardWaits_UntilTheDelay()
    {
        var time = new SteppingTimeProvider(TimeSpan.FromSeconds(30));

        await Guard(time).RunAsync(Ct);

        // 10 minutes of 30 s steps: the guard read the clock about twenty times before it gave up.
        time.Reads.Should().BeInRange(20, 25);
    }

    /// <summary>Each reading of the clock moves it on by <paramref name="step"/>; timers stay real (the poll interval is 1 ms).</summary>
    private sealed class SteppingTimeProvider(TimeSpan step) : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;

        public int Reads { get; private set; }

        public override DateTimeOffset GetUtcNow()
        {
            Reads++;
            _now += step;
            return _now;
        }
    }
}
