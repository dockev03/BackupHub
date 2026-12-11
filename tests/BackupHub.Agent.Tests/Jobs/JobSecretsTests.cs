using BackupHub.Agent.Jobs;
using BackupHub.Agent.Tests.Destinations;
using BackupHub.Contracts.V1;

namespace BackupHub.Agent.Tests.Jobs;

/// <summary>
/// Phase 04, sub-step 04c-1: the answer of <c>GetJobSecrets</c> is used whole or not at all. Only the rclone variables
/// of the repository's remote, a repository <c>rclone:&lt;remote&gt;</c> that cannot read as an option, and a password.
/// </summary>
public sealed class JobSecretsTests
{
    internal const string Password = "Zm9vYmFyLXJlcG9zaXRvcnktcGFzc3dvcmQtdmFsdWU";

    internal const string Repository = "rclone:bhgdrive:BackupHub/0193c6a4-0000-7000-8000-0000000000aa";

    internal static GetJobSecretsResponse Valid()
    {
        var response = new GetJobSecretsResponse { ResticPassword = Password, Repository = Repository };
        response.RcloneEnv.Add(RcloneSecretsTests.Valid().RcloneEnv);
        return response;
    }

    [Fact]
    public void AValidAnswer_IsAccepted()
    {
        var secrets = JobSecrets.TryCreate(Valid());

        secrets.Should().NotBeNull();
        secrets!.Repository.Should().Be(Repository);
        secrets.Rclone.Remote.Should().Be("bhgdrive:BackupHub/0193c6a4-0000-7000-8000-0000000000aa");
        secrets.Password.Should().Be(Password);
        secrets.ToString().Should().NotContain(Password);
    }

    [Fact]
    public void DatabasePasswords_AreKeptByInstance_AndMasked()
    {
        var instanceId = Guid.NewGuid();
        var response = Valid();
        response.DatabasePasswords[instanceId.ToString()] = "db-secret-value";

        var secrets = JobSecrets.TryCreate(response);

        secrets!.DatabasePasswords.Should().Equal(new Dictionary<Guid, string> { [instanceId] = "db-secret-value" });
        secrets.Mask("access denied for db-secret-value").Should().Be("access denied for ***");
    }

    [Theory]
    [InlineData("not-a-guid", "x")]
    [InlineData("00000000-0000-0000-0000-000000000000", "x")]
    [InlineData("0193c6a4-0000-7000-8000-0000000000db", "")]
    [InlineData("0193c6a4-0000-7000-8000-0000000000db", "a\0b")]
    public void AMalformedDatabasePassword_RefusesEverything(string instanceId, string password)
    {
        var response = Valid();
        response.DatabasePasswords[instanceId] = password;

        JobSecrets.TryCreate(response).Should().BeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("bhgdrive:BackupHub/x")]
    [InlineData("rclone:")]
    [InlineData("rclone:-o=x:")]
    [InlineData("rclone:bhgdrive:-x")]
    [InlineData("rclone:other:BackupHub/x")]
    [InlineData("s3:bhgdrive:x")]
    [InlineData("local:/etc")]
    public void ARepositoryOutsideTheRemote_RefusesEverything(string repository)
    {
        var response = Valid();
        response.Repository = repository;

        JobSecrets.TryCreate(response).Should().BeNull();
    }

    [Fact]
    public void AnEmptyOrOversizedPassword_RefusesEverything()
    {
        var empty = Valid();
        empty.ResticPassword = string.Empty;
        var oversized = Valid();
        oversized.ResticPassword = new string('x', JobSecrets.MaxPasswordLength + 1);
        var nul = Valid();
        nul.ResticPassword = "abc\0def";

        JobSecrets.TryCreate(empty).Should().BeNull();
        JobSecrets.TryCreate(oversized).Should().BeNull();
        JobSecrets.TryCreate(nul).Should().BeNull();
    }

    [Theory]
    [InlineData("LD_PRELOAD")]
    [InlineData("PATH")]
    [InlineData("RESTIC_PASSWORD_COMMAND")]
    [InlineData("RESTIC_REPOSITORY")]
    [InlineData("RCLONE_CONFIG")]
    [InlineData("RCLONE_CONFIG_OTHER_TYPE")]
    public void AnyOtherVariable_RefusesEverything(string name)
    {
        var response = Valid();
        response.RcloneEnv[name] = "x";

        JobSecrets.TryCreate(response).Should().BeNull();
    }

    [Fact]
    public void Mask_HidesThePasswordAndTheRcloneSecrets()
    {
        var secrets = JobSecrets.TryCreate(Valid())!;

        var masked = secrets.Mask($"pw {Password} token {RcloneSecretsTests.AccessToken} secret {RcloneSecretsTests.ClientSecret}");

        masked.Should().Be("pw *** token *** secret ***");
    }
}
