using System.Net;
using System.Net.Http.Json;
using BackupHub.Server.IntegrationTests.Infrastructure;

namespace BackupHub.Server.IntegrationTests;

/// <summary>S1 / W06: setup token, first administrator, mandatory TOTP enrolment.</summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class SetupAndEnrollmentTests(PostgresFixture postgres)
{
    private const string TokenMarker = "Initial setup token";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task FreshInstall_LogsTheSetupTokenOnce()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var client = ApiClient.For(factory);

        using var status = await client.GetAsync("/api/v1/setup/status");

        status.StatusCode.Should().Be(HttpStatusCode.OK);
        factory.Logs.Messages.Where(m => m.Contains(TokenMarker, StringComparison.Ordinal)).Should().ContainSingle();
        SetupToken(factory).Length.Should().BeGreaterThanOrEqualTo(43, "32 random bytes");
    }

    [Fact]
    public async Task RestartBeforeSetup_PrintsANewToken_AndTheOldOneNoLongerWorks()
    {
        string connectionString;
        string oldToken;
        await using (var first = await ServerFactory.CreateAsync(postgres))
        {
            using var client = ApiClient.For(first);
            using var status = await client.GetAsync("/api/v1/setup/status");
            oldToken = SetupToken(first);
            connectionString = first.ConnectionString;
        }

        await using var second = await ServerFactory.CreateAsync(postgres, connectionString: connectionString);
        using var secondClient = ApiClient.For(second);
        using var check = await secondClient.PostAsync("/api/v1/setup/token", new { token = oldToken });

        check.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        SetupToken(second).Should().NotBe(oldToken);
    }

    [Fact]
    public async Task WrongToken_IsRefused()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var client = ApiClient.For(factory);

        using var check = await client.PostAsync("/api/v1/setup/token", new { token = "not-the-token" });
        using var admin = await client.PostAsync("/api/v1/setup/admin", new { token = "not-the-token", userName = "admin", password = TestUsers.DefaultPassword });

        check.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        admin.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task ShortPassword_IsRefusedWithTheIdentityErrorCode()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var client = ApiClient.For(factory);
        using var status = await client.GetAsync("/api/v1/setup/status");

        using var admin = await client.PostAsync("/api/v1/setup/admin", new { token = SetupToken(factory), userName = "admin", password = "short" });

        admin.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await admin.Content.ReadAsStringAsync(Ct)).Should().Contain("PasswordTooShort");
        using var stillOpen = await client.GetAsync("/api/v1/setup/status");
        stillOpen.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Wizard_RunsOnce_ThenEnrolsTotp_ThenSetupIsGone()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var client = ApiClient.For(factory);
        using (var status = await client.GetAsync("/api/v1/setup/status"))
        {
            status.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        var token = SetupToken(factory);
        using (var check = await client.PostAsync("/api/v1/setup/token", new { token }))
        {
            check.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        using (var admin = await client.PostAsync("/api/v1/setup/admin", new { token, userName = "admin", password = TestUsers.DefaultPassword, displayName = "Admin" }))
        {
            admin.StatusCode.Should().Be(HttpStatusCode.OK);
            (await admin.Content.ReadFromJsonAsync<StatusBody>(Ct))!.Status.Should().Be("twoFactorEnrollmentRequired");
        }

        // Setup is closed for good, whatever the token.
        foreach (var (method, path) in new[] { ("GET", "/api/v1/setup/status"), ("POST", "/api/v1/setup/token"), ("POST", "/api/v1/setup/admin") })
        {
            using var response = method == "GET"
                ? await client.GetAsync(path)
                : await client.PostAsync(path, new { token, userName = "admin2", password = TestUsers.DefaultPassword });
            response.StatusCode.Should().Be(HttpStatusCode.NotFound, $"{method} {path}");
        }

        // Password-only session: enrolment only.
        using (var me = await client.GetAsync("/api/v1/auth/me"))
        {
            me.StatusCode.Should().Be(HttpStatusCode.OK);
            var body = await me.Content.ReadFromJsonAsync<MeBody>(Ct);
            body!.Roles.Should().Equal("Admin");
            body.DisplayName.Should().Be("Admin");
            body.TwoFactorEnabled.Should().BeFalse();
            body.SecondFactorVerified.Should().BeFalse();
        }

        using (var audit = await client.GetAsync("/api/v1/audit"))
        {
            audit.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        var key = await EnrolAsync(client);

        using (var audit = await client.GetAsync("/api/v1/audit"))
        {
            audit.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // A later sign-in now asks for the TOTP code.
        using var other = ApiClient.For(factory);
        using var login = await other.LoginAsync("admin", TestUsers.DefaultPassword);
        (await login.Content.ReadFromJsonAsync<StatusBody>(Ct))!.Status.Should().Be("twoFactorRequired");
        using var totp = await other.TotpAsync(Totp.Code(key));
        totp.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ExistingUser_AtStartup_ClosesSetup_AndNoTokenIsLogged()
    {
        string connectionString;
        await using (var first = await ServerFactory.CreateAsync(postgres))
        {
            await TestUsers.CreateAsync(first);
            connectionString = first.ConnectionString;
        }

        await using var second = await ServerFactory.CreateAsync(postgres, connectionString: connectionString);
        using var client = ApiClient.For(second);
        using var status = await client.GetAsync("/api/v1/setup/status");

        status.StatusCode.Should().Be(HttpStatusCode.NotFound);
        second.Logs.Messages.Should().NotContain(m => m.Contains(TokenMarker, StringComparison.Ordinal));
    }

    [Fact]
    public async Task UnenrolledAccount_SignsInWithPassword_ForEnrolmentOnly()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        var user = await TestUsers.CreateAsync(factory, enrolled: false);
        using var client = ApiClient.For(factory);

        using var login = await client.LoginAsync(user.UserName, user.Password);

        (await login.Content.ReadFromJsonAsync<StatusBody>(Ct))!.Status.Should().Be("twoFactorEnrollmentRequired");
        using (var audit = await client.GetAsync("/api/v1/audit"))
        {
            audit.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        await EnrolAsync(client);
    }

    [Fact]
    public async Task Enrolment_RefusesAWrongCode_AndANewSetupRotatesTheKey()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        var user = await TestUsers.CreateAsync(factory, enrolled: false);
        using var client = ApiClient.For(factory);
        using var login = await client.LoginAsync(user.UserName, user.Password);

        using var firstSetup = await client.PostAsync("/api/v1/auth/2fa/setup");
        var firstKey = (await firstSetup.Content.ReadFromJsonAsync<SetupBody>(Ct))!.SharedKey;
        using var secondSetup = await client.PostAsync("/api/v1/auth/2fa/setup");
        secondSetup.StatusCode.Should().Be(HttpStatusCode.OK, "the enrolment session survives the key reset");
        var secondKey = (await secondSetup.Content.ReadFromJsonAsync<SetupBody>(Ct))!.SharedKey;
        secondKey.Should().NotBe(firstKey);

        using (var wrong = await client.PostAsync("/api/v1/auth/2fa/verify", new { code = Totp.WrongCode(secondKey) }))
        {
            wrong.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        using (var stale = await client.PostAsync("/api/v1/auth/2fa/verify", new { code = Totp.Code(firstKey) }))
        {
            stale.StatusCode.Should().Be(HttpStatusCode.BadRequest, "an abandoned key never becomes valid");
        }

        using var right = await client.PostAsync("/api/v1/auth/2fa/verify", new { code = Totp.Code(secondKey) });
        right.StatusCode.Should().Be(HttpStatusCode.OK);

        using var again = await client.PostAsync("/api/v1/auth/2fa/setup");
        again.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    /// <summary>Runs setup + verify on a password-only session and returns the authenticator key.</summary>
    private static async Task<string> EnrolAsync(ApiClient client)
    {
        using var setup = await client.PostAsync("/api/v1/auth/2fa/setup");
        setup.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await setup.Content.ReadFromJsonAsync<SetupBody>(Ct);
        body!.AuthenticatorUri.Should().StartWith("otpauth://totp/").And.Contain($"secret={body.SharedKey}");

        using var verify = await client.PostAsync("/api/v1/auth/2fa/verify", new { code = Totp.Code(body.SharedKey) });
        verify.StatusCode.Should().Be(HttpStatusCode.OK);
        (await verify.Content.ReadFromJsonAsync<CodesBody>(Ct))!.RecoveryCodes.Should().HaveCount(10).And.OnlyHaveUniqueItems();

        using var me = await client.GetAsync("/api/v1/auth/me");
        var meBody = await me.Content.ReadFromJsonAsync<MeBody>(Ct);
        meBody!.TwoFactorEnabled.Should().BeTrue();
        meBody.SecondFactorVerified.Should().BeTrue();
        return body.SharedKey;
    }

    private static string SetupToken(ServerFactory factory)
    {
        var message = factory.Logs.Messages.Single(m => m.Contains(TokenMarker, StringComparison.Ordinal));
        return message[(message.LastIndexOf(": ", StringComparison.Ordinal) + 2)..].Trim();
    }

    private sealed record StatusBody(string Status);

    private sealed record MeBody(string UserName, string? DisplayName, IReadOnlyList<string> Roles, bool TwoFactorEnabled, bool SecondFactorVerified);

    private sealed record SetupBody(string SharedKey, string AuthenticatorUri);

    private sealed record CodesBody(IReadOnlyList<string> RecoveryCodes);
}
