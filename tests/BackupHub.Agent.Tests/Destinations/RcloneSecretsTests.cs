using BackupHub.Agent.Destinations;
using BackupHub.Contracts.V1;

namespace BackupHub.Agent.Tests.Destinations;

/// <summary>
/// Phase 04, sub-step 04a-2: the agent accepts from the server only the rclone variables of the remote it tests, so the
/// server can never set another variable of the child process (S1, S5).
/// </summary>
public sealed class RcloneSecretsTests
{
    internal const string AccessToken = "ya29.access-token-value";
    internal const string RefreshToken = "1//refresh-token-value";
    internal const string ClientSecret = "GOCSPX-client-secret";

    internal static GetDestinationSecretsResponse Valid()
    {
        var response = new GetDestinationSecretsResponse { Remote = "bhgdrive:" };
        response.RcloneEnv["RCLONE_CONFIG_BHGDRIVE_TYPE"] = "drive";
        response.RcloneEnv["RCLONE_CONFIG_BHGDRIVE_CLIENT_ID"] = "client-id.apps.googleusercontent.com";
        response.RcloneEnv["RCLONE_CONFIG_BHGDRIVE_CLIENT_SECRET"] = ClientSecret;
        response.RcloneEnv["RCLONE_CONFIG_BHGDRIVE_SCOPE"] = "drive.file";
        response.RcloneEnv["RCLONE_CONFIG_BHGDRIVE_TOKEN"] =
            $$"""{"access_token":"{{AccessToken}}","token_type":"Bearer","refresh_token":"{{RefreshToken}}","expiry":"2026-12-10T10:00:00Z"}""";
        return response;
    }

    [Fact]
    public void AValidConfiguration_IsAccepted()
    {
        var secrets = RcloneSecrets.TryCreate(Valid());

        secrets.Should().NotBeNull();
        secrets!.Remote.Should().Be("bhgdrive:");
        secrets.Environment.Should().HaveCount(5);
        secrets.ToString().Should().NotContain(ClientSecret);
    }

    [Theory]
    [InlineData("LD_PRELOAD")]
    [InlineData("PATH")]
    [InlineData("RCLONE_CONFIG")]
    [InlineData("RCLONE_PASSWORD_COMMAND")]
    [InlineData("RCLONE_CONFIG_OTHER_TYPE")]
    [InlineData("RCLONE_CONFIG_BHGDRIVE_")]
    [InlineData("rclone_config_bhgdrive_type")]
    public void AnyOtherVariable_RefusesTheWholeConfiguration(string name)
    {
        var response = Valid();
        response.RcloneEnv[name] = "x";

        RcloneSecrets.TryCreate(response).Should().BeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("bhgdrive")]
    [InlineData("BHGDRIVE:")]
    [InlineData("other:")]
    [InlineData("bhgdrive:-x")]
    [InlineData("/etc/passwd")]
    [InlineData("--config=/tmp/x")]
    [InlineData("bhgdrive:a\0b")]
    public void AnInvalidRemote_IsRefused(string remote)
    {
        var response = Valid();
        response.Remote = remote;

        RcloneSecrets.TryCreate(response).Should().BeNull();
    }

    [Fact]
    public void TooManyOrNoVariables_AreRefused()
    {
        var tooMany = Valid();
        for (var i = 0; i < RcloneSecrets.MaxVariables; i++)
        {
            tooMany.RcloneEnv[$"RCLONE_CONFIG_BHGDRIVE_X{i}"] = "x";
        }

        RcloneSecrets.TryCreate(tooMany).Should().BeNull();
        RcloneSecrets.TryCreate(new GetDestinationSecretsResponse { Remote = "bhgdrive:" }).Should().BeNull();
    }

    [Fact]
    public void AValueWithANulCharacterOrTooLong_IsRefused()
    {
        var nul = Valid();
        nul.RcloneEnv["RCLONE_CONFIG_BHGDRIVE_SCOPE"] = "drive\0";
        var tooLong = Valid();
        tooLong.RcloneEnv["RCLONE_CONFIG_BHGDRIVE_SCOPE"] = new string('a', RcloneSecrets.MaxValueLength + 1);

        RcloneSecrets.TryCreate(nul).Should().BeNull();
        RcloneSecrets.TryCreate(tooLong).Should().BeNull();
    }

    [Fact]
    public void Mask_HidesTheValuesAndTheFieldsOfTheToken()
    {
        var secrets = RcloneSecrets.TryCreate(Valid())!;

        var masked = secrets.Mask($"bad {AccessToken} / {RefreshToken} / {ClientSecret} on drive");

        masked.Should().Be("bad *** / *** / *** on drive");
    }
}
