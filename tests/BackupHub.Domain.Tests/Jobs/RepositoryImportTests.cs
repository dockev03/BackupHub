using BackupHub.Domain.Jobs;

namespace BackupHub.Domain.Tests.Jobs;

/// <summary>F45: an imported repository keeps the path and the password of the instance it comes from.</summary>
public sealed class RepositoryImportTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 14, 10, 0, 0, TimeSpan.FromHours(1));

    [Fact]
    public void Import_KeepsThePathThePasswordAndTheInitialization_InUtc()
    {
        var agentId = Guid.CreateVersion7();
        var repository = Repository.Import(Guid.CreateVersion7(), agentId, Guid.CreateVersion7(), "BackupHub", "BackupHub/0193a1b2-agent_1", "protected", At.AddDays(-3), At);

        repository.AgentId.Should().Be(agentId);
        repository.Path.Should().Be("BackupHub/0193a1b2-agent_1");
        repository.EncryptedPassword.Should().Be("protected");
        repository.CreatedAt.Offset.Should().Be(TimeSpan.Zero);
        repository.InitializedAt.Should().Be(At.AddDays(-3));
        repository.InitializedAt!.Value.Offset.Should().Be(TimeSpan.Zero);
    }

    [Theory]
    [InlineData("BackupHub/a")]
    [InlineData("BackupHub/0193a1b2-c3d4_e5")]
    public void IsImportablePath_AcceptsAFolderOfTheRootFolder(string path) =>
        Repository.IsImportablePath("BackupHub", path).Should().BeTrue();

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("BackupHub")]
    [InlineData("BackupHub/")]
    [InlineData("Other/agent")]
    [InlineData("BackupHubX/agent")]
    [InlineData("BackupHub/../agent")]
    [InlineData("BackupHub/a/b")]
    [InlineData("BackupHub/a b")]
    [InlineData("BackupHub/é")]
    public void IsImportablePath_RefusesAnythingElse(string? path) =>
        Repository.IsImportablePath("BackupHub", path).Should().BeFalse();

    [Fact]
    public void IsImportablePath_RefusesAFolderNameOver64Characters()
    {
        Repository.IsImportablePath("BackupHub", "BackupHub/" + new string('a', 64)).Should().BeTrue();
        Repository.IsImportablePath("BackupHub", "BackupHub/" + new string('a', 65)).Should().BeFalse();
    }

    [Fact]
    public void Import_RefusesAPathOutsideTheRootFolder_OrNoPassword()
    {
        var outside = () => Repository.Import(Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), "BackupHub", "Other/agent", "protected", null, At);
        var noPassword = () => Repository.Import(Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), "BackupHub", "BackupHub/agent", string.Empty, null, At);

        outside.Should().Throw<ArgumentException>().WithParameterName("path");
        noPassword.Should().Throw<ArgumentException>();
    }
}
