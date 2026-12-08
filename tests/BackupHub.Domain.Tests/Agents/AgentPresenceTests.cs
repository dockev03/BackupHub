using BackupHub.Domain.Agents;

namespace BackupHub.Domain.Tests.Agents;

/// <summary>What <c>Hello</c> and <c>Heartbeat</c> change on an agent (sub-step 02b-1a).</summary>
public sealed class AgentPresenceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);

    private static Agent NewAgent()
    {
        var description = AgentDescription.TryCreate("vps-01", "linux", "Debian 13", "x64", "0.2.0", null, null, out _)!;
        return Agent.Enroll(Guid.NewGuid(), description, Now);
    }

    [Fact]
    public void MarkSeen_SetsLastSeenAtInUtc()
    {
        var agent = NewAgent();

        agent.MarkSeen(new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.FromHours(1)));

        agent.LastSeenAt.Should().Be(Now.AddHours(1));
        agent.LastSeenAt!.Value.Offset.Should().Be(TimeSpan.Zero);
    }

    [Fact]
    public void MarkSeen_NeverMovesBack()
    {
        var agent = NewAgent();
        agent.MarkSeen(Now.AddMinutes(5));

        agent.MarkSeen(Now);

        agent.LastSeenAt.Should().Be(Now.AddMinutes(5));
    }

    [Fact]
    public void Declare_StoresRootsAndHooksWithoutDuplicates()
    {
        var agent = NewAgent();
        var configuration = AgentLocalConfiguration.TryCreate(["/srv", "/home", "/srv"], ["stop-db"], out var error);
        configuration.Should().NotBeNull(error);

        agent.Declare(configuration!);

        agent.AllowedRoots.Should().Equal("/srv", "/home");
        agent.AvailableHooks.Should().Equal("stop-db");
    }

    [Fact]
    public void LocalConfiguration_EmptyIsAccepted()
    {
        var configuration = AgentLocalConfiguration.TryCreate(null, [], out _);

        configuration.Should().NotBeNull();
        configuration!.AllowedRoots.Should().BeEmpty();
        configuration.AvailableHooks.Should().BeEmpty();
    }

    public static TheoryData<string[], string[], string> InvalidConfigurations => new()
    {
        { [""], [], "allowedRoots" },
        { ["/srv\n/etc"], [], "allowedRoots" },
        { [new string('a', AgentLocalConfiguration.RootMaxLength + 1)], [], "allowedRoots" },
        { [.. Enumerable.Range(0, AgentLocalConfiguration.MaxRoots + 1).Select(i => $"/r{i}")], [], "allowedRoots" },
        { [], [" "], "availableHooks" },
        { [], ["hook\u0007"], "availableHooks" },
        { [], [new string('h', AgentLocalConfiguration.HookNameMaxLength + 1)], "availableHooks" },
        { [], [.. Enumerable.Range(0, AgentLocalConfiguration.MaxHooks + 1).Select(i => $"h{i}")], "availableHooks" },
    };

    [Theory]
    [MemberData(nameof(InvalidConfigurations))]
    public void LocalConfiguration_InvalidValues_AreRefused(string[] roots, string[] hooks, string expected)
    {
        var configuration = AgentLocalConfiguration.TryCreate(roots, hooks, out var error);

        configuration.Should().BeNull();
        error.Should().Be(expected);
    }

    [Fact]
    public void DiskUsage_ValidValues_AreAccepted()
    {
        var disk = DiskUsage.TryCreate("/", 100, 40);

        disk.Should().NotBeNull();
        disk!.MountPoint.Should().Be("/");
        disk.FreeBytes.Should().Be(40);
    }

    [Theory]
    [InlineData("", 100UL, 40UL)]
    [InlineData("/mnt\ndata", 100UL, 40UL)]
    [InlineData("/", 100UL, 101UL)]
    public void DiskUsage_InvalidValues_AreRefused(string mountPoint, ulong total, ulong free) =>
        DiskUsage.TryCreate(mountPoint, total, free).Should().BeNull();

    [Fact]
    public void DiskUsage_OverlongMountPoint_IsRefused() =>
        DiskUsage.TryCreate(new string('m', DiskUsage.MountPointMaxLength + 1), 1, 0).Should().BeNull();
}
