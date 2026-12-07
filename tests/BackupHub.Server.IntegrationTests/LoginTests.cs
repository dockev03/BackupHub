using System.Net;
using System.Net.Http.Json;
using BackupHub.Infrastructure.Identity;
using BackupHub.Infrastructure.Persistence;
using BackupHub.Server.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BackupHub.Server.IntegrationTests;

/// <summary>SECURITY.md S1: password + TOTP, recovery codes, lockout, cookie, session invalidation.</summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class LoginTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Password_ThenValidTotp_SignsIn()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        var user = await TestUsers.CreateAsync(factory);
        using var client = ApiClient.For(factory);

        using var login = await client.LoginAsync(user.UserName, user.Password);
        (await login.Content.ReadFromJsonAsync<StatusBody>(Ct))!.Status.Should().Be("twoFactorRequired");
        using (var meBefore = await client.GetAsync("/api/v1/auth/me"))
        {
            meBefore.StatusCode.Should().Be(HttpStatusCode.Unauthorized, "the password alone opens no session");
        }

        using var totp = await client.TotpAsync(Totp.Code(user.AuthenticatorKey!));
        totp.StatusCode.Should().Be(HttpStatusCode.OK);
        (await totp.Content.ReadFromJsonAsync<StatusBody>(Ct))!.Status.Should().Be("signedIn");

        using var me = await client.GetAsync("/api/v1/auth/me");
        me.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await me.Content.ReadFromJsonAsync<MeBody>(Ct);
        body!.UserName.Should().Be(user.UserName);
        body.Roles.Should().Equal("Admin");
        body.TwoFactorEnabled.Should().BeTrue();
        body.SecondFactorVerified.Should().BeTrue();
    }

    [Fact]
    public async Task Totp_WithSpaces_IsAccepted()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        var user = await TestUsers.CreateAsync(factory);
        using var client = ApiClient.For(factory);
        using var login = await client.LoginAsync(user.UserName, user.Password);

        var code = Totp.Code(user.AuthenticatorKey!);
        using var totp = await client.TotpAsync($"{code[..3]} {code[3..]}");

        totp.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task InvalidTotp_IsRefused()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        var user = await TestUsers.CreateAsync(factory);
        using var client = ApiClient.For(factory);
        using var login = await client.LoginAsync(user.UserName, user.Password);

        using var totp = await client.TotpAsync(Totp.WrongCode(user.AuthenticatorKey!));

        totp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using var me = await client.GetAsync("/api/v1/auth/me");
        me.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Totp_WithoutPasswordStep_IsRefused()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        var user = await TestUsers.CreateAsync(factory);
        using var client = ApiClient.For(factory);

        using var totp = await client.TotpAsync(Totp.Code(user.AuthenticatorKey!));

        totp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData("unknown-user", TestUsers.DefaultPassword)]
    [InlineData(null, "wrong password!")]
    public async Task WrongCredentials_GetTheSameAnswer(string? userName, string password)
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        var user = await TestUsers.CreateAsync(factory);
        using var client = ApiClient.For(factory);

        using var login = await client.LoginAsync(userName ?? user.UserName, password);

        login.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await login.Content.ReadAsStringAsync(Ct)).Should().Contain("Invalid credentials.");
    }

    [Fact]
    public async Task RecoveryCode_WorksOnlyOnce()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        var user = await TestUsers.CreateAsync(factory);
        var code = user.RecoveryCodes[0];

        using (var first = ApiClient.For(factory))
        {
            using var login = await first.LoginAsync(user.UserName, user.Password);
            using var recovery = await first.RecoveryAsync(code);
            recovery.StatusCode.Should().Be(HttpStatusCode.OK);
            using var me = await first.GetAsync("/api/v1/auth/me");
            me.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using var second = ApiClient.For(factory);
        using var secondLogin = await second.LoginAsync(user.UserName, user.Password);
        using var reused = await second.RecoveryAsync(code);
        reused.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task RecoveryCodes_AreStoredHashed()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        var user = await TestUsers.CreateAsync(factory);

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BackupHubDbContext>();
        var stored = await db.UserTokens.Where(t => t.UserId == user.Id && t.Name == "RecoveryCodes").Select(t => t.Value).SingleAsync(Ct);

        stored.Should().NotBeNullOrEmpty();
        foreach (var code in user.RecoveryCodes)
        {
            stored.Should().NotContain(code);
            stored.Should().Contain(HashedRecoveryCodesUserStore.Hash(code));
        }
    }

    [Fact]
    public async Task Lockout_AfterTheConfiguredNumberOfFailures()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres, new Dictionary<string, string?>
        {
            ["BackupHub:Auth:LockoutMaxFailedAttempts"] = "3",
        });
        var user = await TestUsers.CreateAsync(factory);
        using var client = ApiClient.For(factory);

        for (var i = 0; i < 2; i++)
        {
            using var failed = await client.LoginAsync(user.UserName, "wrong password!");
            failed.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        using (var third = await client.LoginAsync(user.UserName, "wrong password!"))
        {
            third.StatusCode.Should().Be(HttpStatusCode.Locked);
        }

        using var correct = await client.LoginAsync(user.UserName, user.Password);
        correct.StatusCode.Should().Be(HttpStatusCode.Locked, "the right password does not open a locked account");
    }

    [Fact]
    public async Task Lockout_CountsWrongTotpCodes()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres, new Dictionary<string, string?>
        {
            ["BackupHub:Auth:LockoutMaxFailedAttempts"] = "3",
        });
        var user = await TestUsers.CreateAsync(factory);
        using var client = ApiClient.For(factory);
        using var login = await client.LoginAsync(user.UserName, user.Password);

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 3; i++)
        {
            using var totp = await client.TotpAsync(Totp.WrongCode(user.AuthenticatorKey!));
            statuses.Add(totp.StatusCode);
        }

        statuses.Should().Equal(HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.Locked);
    }

    [Fact]
    public async Task Lockout_CountsWrongRecoveryCodes()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres, new Dictionary<string, string?>
        {
            ["BackupHub:Auth:LockoutMaxFailedAttempts"] = "3",
        });
        var user = await TestUsers.CreateAsync(factory);
        using var client = ApiClient.For(factory);
        using var login = await client.LoginAsync(user.UserName, user.Password);

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 3; i++)
        {
            using var recovery = await client.RecoveryAsync("AAAAA-BBBBB");
            statuses.Add(recovery.StatusCode);
        }

        statuses.Should().Equal(HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.Locked);
    }

    [Fact]
    public async Task LockedAccount_CannotUseARecoveryCode()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres, new Dictionary<string, string?>
        {
            ["BackupHub:Auth:LockoutMaxFailedAttempts"] = "2",
        });
        var user = await TestUsers.CreateAsync(factory);
        using var client = ApiClient.For(factory);
        using var login = await client.LoginAsync(user.UserName, user.Password);
        for (var i = 0; i < 2; i++)
        {
            using var totp = await client.TotpAsync(Totp.WrongCode(user.AuthenticatorKey!));
        }

        using var recovery = await client.RecoveryAsync(user.RecoveryCodes[0]);

        recovery.StatusCode.Should().Be(HttpStatusCode.Locked);
    }

    [Fact]
    public async Task SessionCookie_IsSecureHttpOnlyStrict_OverHttps()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        var user = await TestUsers.CreateAsync(factory);
        using var client = ApiClient.For(factory);
        using var login = await client.LoginAsync(user.UserName, user.Password);

        using var totp = await client.TotpAsync(Totp.Code(user.AuthenticatorKey!));

        var session = totp.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("__Host-session=", StringComparison.Ordinal)).ToLowerInvariant();
        session.Should().Contain("; secure").And.Contain("; httponly").And.Contain("samesite=strict").And.Contain("path=/");
        var xsrf = totp.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("XSRF-TOKEN=", StringComparison.Ordinal)).ToLowerInvariant();
        xsrf.Should().Contain("; secure").And.NotContain("httponly");
    }

    [Fact]
    public async Task PlainHttpMode_SignInWorks_AndCookiesAreNotSecure()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres, new Dictionary<string, string?>
        {
            ["BackupHub:Ui:AllowInsecureHttp"] = "true",
        });
        factory.ClientOptions.BaseAddress = new Uri("http://localhost");
        var user = await TestUsers.CreateAsync(factory);
        using var client = ApiClient.For(factory);

        using var login = await client.LoginAsync(user.UserName, user.Password);
        login.StatusCode.Should().Be(HttpStatusCode.OK);
        using var totp = await client.TotpAsync(Totp.Code(user.AuthenticatorKey!));
        totp.StatusCode.Should().Be(HttpStatusCode.OK);
        using var me = await client.GetAsync("/api/v1/auth/me");
        me.StatusCode.Should().Be(HttpStatusCode.OK);

        var session = totp.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("session=", StringComparison.Ordinal)).ToLowerInvariant();
        session.Should().NotContain("secure").And.Contain("httponly").And.Contain("samesite=strict");
    }

    [Fact]
    public async Task Logout_EndsEverySessionOfTheAccount()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        var user = await TestUsers.CreateAsync(factory);
        using var first = ApiClient.For(factory);
        using var second = ApiClient.For(factory);
        await first.SignInAsync(user);
        await second.SignInAsync(user);

        using var logout = await first.PostAsync("/api/v1/auth/logout");
        logout.StatusCode.Should().Be(HttpStatusCode.NoContent);

        using var meFirst = await first.GetAsync("/api/v1/auth/me");
        meFirst.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using var meSecond = await second.GetAsync("/api/v1/auth/me");
        meSecond.StatusCode.Should().Be(HttpStatusCode.Unauthorized, "the other session's cookie is invalidated too");
    }

    [Fact]
    public async Task FullSession_SurvivesSecurityStampRevalidation()
    {
        // The stamp is checked on every request; the "second factor done" claim must be kept each time.
        await using var factory = await ServerFactory.CreateAsync(postgres);
        var user = await TestUsers.CreateAsync(factory);
        using var client = ApiClient.For(factory);
        await client.SignInAsync(user);

        for (var i = 0; i < 3; i++)
        {
            using var audit = await client.GetAsync("/api/v1/audit");
            audit.StatusCode.Should().Be(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task RecoveryCodes_CanBeRegenerated_AndOldOnesStopWorking()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        var user = await TestUsers.CreateAsync(factory);
        using var client = ApiClient.For(factory);
        await client.SignInAsync(user);

        using var regenerate = await client.PostAsync("/api/v1/auth/2fa/recovery-codes");
        regenerate.StatusCode.Should().Be(HttpStatusCode.OK);
        var codes = (await regenerate.Content.ReadFromJsonAsync<CodesBody>(Ct))!.RecoveryCodes;
        codes.Should().HaveCount(10).And.NotIntersectWith(user.RecoveryCodes);

        using var other = ApiClient.For(factory);
        using var login = await other.LoginAsync(user.UserName, user.Password);
        using var old = await other.RecoveryAsync(user.RecoveryCodes[0]);
        old.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using var fresh = await other.RecoveryAsync(codes[0].ToLowerInvariant());
        fresh.StatusCode.Should().Be(HttpStatusCode.OK, "case does not matter");
    }

    private sealed record StatusBody(string Status);

    private sealed record MeBody(Guid Id, string UserName, IReadOnlyList<string> Roles, bool TwoFactorEnabled, bool SecondFactorVerified);

    private sealed record CodesBody(IReadOnlyList<string> RecoveryCodes);
}
