using BackupHub.Domain.Jobs;

namespace BackupHub.Domain.Tests.Jobs;

public sealed class RepositoryTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void PathFor_IsTheRootFolderThenTheAgentId()
    {
        var agentId = Guid.Parse("0193a1c0-1111-7000-8000-000000000001");

        Repository.PathFor("Backups/Home", agentId).Should().Be("Backups/Home/0193a1c0-1111-7000-8000-000000000001");
    }

    [Fact]
    public void Create_KeepsThePath_AndHasNeverBeenRevealed()
    {
        var agentId = Guid.NewGuid();
        var destinationId = Guid.NewGuid();
        var repository = Repository.Create(Guid.NewGuid(), agentId, destinationId, "BackupHub", "cipher", Now);

        repository.AgentId.Should().Be(agentId);
        repository.DestinationId.Should().Be(destinationId);
        repository.Path.Should().Be($"BackupHub/{agentId:D}");
        repository.EncryptedPassword.Should().Be("cipher");
        repository.PasswordRevealedAt.Should().BeNull();
        repository.CreatedAt.Should().Be(Now);
    }

    [Fact]
    public void MarkRevealed_RemembersTheLastTime()
    {
        var repository = Repository.Create(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "BackupHub", "cipher", Now);

        repository.MarkRevealed(Now.AddDays(1));

        repository.PasswordRevealedAt.Should().Be(Now.AddDays(1));
    }

    [Fact]
    public void MarkInitialized_KeepsTheFirstTime()
    {
        var repository = Repository.Create(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "BackupHub", "cipher", Now);
        repository.InitializedAt.Should().BeNull();

        repository.MarkInitialized(Now.AddHours(1)).Should().BeTrue();
        repository.MarkInitialized(Now.AddHours(2)).Should().BeFalse();

        repository.InitializedAt.Should().Be(Now.AddHours(1));
    }

    [Fact]
    public void Create_WithoutCipher_Throws()
    {
        var create = () => Repository.Create(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "BackupHub", string.Empty, Now);
        create.Should().Throw<ArgumentException>();
    }
}
