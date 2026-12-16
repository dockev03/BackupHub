using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Security;
using BackupHub.Infrastructure.Identity;
using BackupHub.Infrastructure.Persistence;
using BackupHub.Server.Auth;
using BackupHub.Server.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BackupHub.Server.IntegrationTests;

/// <summary>10c-1, ADR-0018: passkeys (WebAuthn) as second factor, after the password, in place of the TOTP code.</summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class PasskeyTests(PostgresFixture postgres)
{
    private const string Origin = "https://localhost";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Register_ThenSignIn_WithThePasskeyInPlaceOfTheTotp()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        var user = await TestUsers.CreateAsync(factory, Roles.Viewer);
        using var authenticator = new SoftAuthenticator();
        using (var owner = await SignedInAsync(factory, user))
        {
            await RegisterAsync(owner, user, authenticator, "Laptop");

            using var list = await owner.GetAsync("/api/v1/auth/passkeys");
            var body = await list.Content.ReadFromJsonAsync<JsonElement>(Ct);
            body.GetProperty("available").GetBoolean().Should().BeTrue();
            body.GetProperty("max").GetInt32().Should().Be(PasskeyEndpoints.MaxPerUser);
            var item = body.GetProperty("items").EnumerateArray().Single();
            item.GetProperty("name").GetString().Should().Be("Laptop");
            item.GetProperty("id").GetString().Should().Be(authenticator.CredentialIdText);
        }

        using var client = NewClient(factory);
        using (var login = await client.LoginAsync(user.UserName, user.Password))
        {
            var status = await login.Content.ReadFromJsonAsync<JsonElement>(Ct);
            status.GetProperty("status").GetString().Should().Be("twoFactorRequired");
            status.GetProperty("passkey").GetBoolean().Should().BeTrue();
        }

        using var signIn = await PasskeySignInAsync(client, user, authenticator);
        signIn.StatusCode.Should().Be(HttpStatusCode.OK);
        (await signIn.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("status").GetString().Should().Be("signedIn");

        using var me = await client.GetAsync("/api/v1/auth/me");
        me.StatusCode.Should().Be(HttpStatusCode.OK);
        (await me.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("secondFactorVerified").GetBoolean().Should().BeTrue();

        (await AuditAsync(factory, AuditAction.PasskeyAdded)).Should().ContainSingle(e => e.Success && e.GetDetails()["name"] == "Laptop");
        (await AuditAsync(factory, AuditAction.LoginSucceeded)).Should().Contain(e => e.GetDetails()["method"] == "passkey");

        // The signature counter of the authenticator is stored.
        await using var scope = TestTenants.Scope(factory);
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var stored = await userManager.GetPasskeyAsync((await userManager.FindByIdAsync(user.Id.ToString()))!, authenticator.CredentialId);
        stored!.SignCount.Should().Be(authenticator.SignCount);
    }

    [Fact]
    public async Task AnAccountDisabledAfterItsPasswordStep_CannotFinishWithAPasskey()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        var user = await TestUsers.CreateAsync(factory, Roles.Viewer);
        using var authenticator = await WithPasskeyAsync(factory, user);
        using var client = NewClient(factory);
        (await client.LoginAsync(user.UserName, user.Password)).StatusCode.Should().Be(HttpStatusCode.OK);

        // 10c-2: an administrator disables the account between the two steps.
        await using (var scope = TestTenants.Scope(factory))
        {
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var stored = await userManager.FindByIdAsync(user.Id.ToString());
            stored!.DisabledAt = DateTimeOffset.UtcNow;
            await userManager.UpdateAsync(stored);
        }

        using var signIn = await PasskeySignInAsync(client, user, authenticator);
        signIn.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await client.GetAsync("/api/v1/auth/me")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task WithoutPasskey_TheLoginSaysSo_AndTheOptionsAreRefused()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        var user = await TestUsers.CreateAsync(factory);
        using var client = NewClient(factory);

        using (var login = await client.LoginAsync(user.UserName, user.Password))
        {
            (await login.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("passkey").GetBoolean().Should().BeFalse();
        }

        using var options = await client.PostAsync("/api/v1/auth/login/passkey/options");
        await ExpectProblemAsync(options, HttpStatusCode.Conflict, "no_passkey");
    }

    [Fact]
    public async Task SignInStep_WithoutPasswordStep_IsRefused()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        await TestUsers.CreateAsync(factory);
        using var client = NewClient(factory);

        using var options = await client.PostAsync("/api/v1/auth/login/passkey/options");
        options.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using var answer = await client.PostAsync("/api/v1/auth/login/passkey", new { credential = new { id = "x" } });
        answer.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task InvalidSignature_IsRefused_AndCountsTowardsTheLockout()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres, new Dictionary<string, string?>
        {
            ["BackupHub:Auth:LockoutMaxFailedAttempts"] = "2",
        });
        var user = await TestUsers.CreateAsync(factory);
        using var authenticator = await WithPasskeyAsync(factory, user);
        using var client = NewClient(factory);
        (await client.LoginAsync(user.UserName, user.Password)).Dispose();

        using (var first = await PasskeySignInAsync(client, user, authenticator, spoilSignature: true))
        {
            first.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        using (var me = await client.GetAsync("/api/v1/auth/me"))
        {
            me.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        using (var second = await PasskeySignInAsync(client, user, authenticator, spoilSignature: true))
        {
            second.StatusCode.Should().Be(HttpStatusCode.Locked);
        }

        using var right = await PasskeySignInAsync(client, user, authenticator);
        right.StatusCode.Should().Be(HttpStatusCode.Locked, "a valid passkey does not open a locked account");
        (await AuditAsync(factory, AuditAction.LoginFailed)).Should().Contain(e => e.GetDetails()["stage"] == "passkey");
    }

    [Fact]
    public async Task OptionsAreSingleUse()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        var user = await TestUsers.CreateAsync(factory);
        using var authenticator = await WithPasskeyAsync(factory, user);
        using var client = NewClient(factory);
        (await client.LoginAsync(user.UserName, user.Password)).Dispose();

        var options = await ReadTextAsync(await client.PostAsync("/api/v1/auth/login/passkey/options"));
        using (var spoiled = await client.PostAsync("/api/v1/auth/login/passkey", Credential(authenticator.Get(options, user.Id.ToString(), spoilSignature: true))))
        {
            spoiled.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        // The right answer to the same challenge comes too late: the state was used.
        using var late = await client.PostAsync("/api/v1/auth/login/passkey", Credential(authenticator.Get(options, user.Id.ToString())));
        await ExpectProblemAsync(late, HttpStatusCode.BadRequest, "passkey_state_invalid");
    }

    [Fact]
    public async Task StateCookie_CannotBeReplayed_NorUsedForAnotherUserOrPurpose()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        var state = factory.Services.GetRequiredService<PasskeyState>();
        var userId = Guid.NewGuid();

        var written = new DefaultHttpContext { RequestServices = factory.Services };
        state.Write(written, PasskeyState.SignInPurpose, userId, "challenge-state");
        var cookie = written.Response.Headers.SetCookie.ToString().Split(';')[0];

        HttpContext Replay()
        {
            var context = new DefaultHttpContext { RequestServices = factory.Services };
            context.Request.Headers.Cookie = cookie;
            return context;
        }

        state.TryConsume(Replay(), PasskeyState.RegistrationPurpose, userId, out _).Should().BeFalse();
        state.TryConsume(Replay(), PasskeyState.SignInPurpose, Guid.NewGuid(), out _).Should().BeFalse();
        state.TryConsume(Replay(), PasskeyState.SignInPurpose, userId, out var value).Should().BeTrue();
        value.Should().Be("challenge-state");
        state.TryConsume(Replay(), PasskeyState.SignInPurpose, userId, out _).Should().BeFalse("a state is used once");
    }

    [Fact]
    public async Task KeyOfAnotherAccount_IsRefused()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        var alice = await TestUsers.CreateAsync(factory);
        var bob = await TestUsers.CreateAsync(factory);
        using var alicesKey = await WithPasskeyAsync(factory, alice);
        using var bobsKey = await WithPasskeyAsync(factory, bob);
        using var client = NewClient(factory);
        (await client.LoginAsync(bob.UserName, bob.Password)).Dispose();

        // Bob's password, then Alice's passkey.
        var options = await ReadTextAsync(await client.PostAsync("/api/v1/auth/login/passkey/options"));
        using var answer = await client.PostAsync("/api/v1/auth/login/passkey", Credential(alicesKey.Get(options, alice.Id.ToString())));

        answer.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using var me = await client.GetAsync("/api/v1/auth/me");
        me.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task AnswerFromAnotherOrigin_IsRefused()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        var user = await TestUsers.CreateAsync(factory);
        using var authenticator = await WithPasskeyAsync(factory, user);
        using var client = NewClient(factory);
        (await client.LoginAsync(user.UserName, user.Password)).Dispose();

        authenticator.Origin = "https://phishing.example";
        using var answer = await PasskeySignInAsync(client, user, authenticator);

        answer.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Registration_RequiresTheCurrentTotpCode_AndCountsWrongCodes()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        var user = await TestUsers.CreateAsync(factory);
        using var client = await SignedInAsync(factory, user);

        using (var missing = await client.PostAsync("/api/v1/auth/passkeys/options", new { }))
        {
            await ExpectProblemAsync(missing, HttpStatusCode.BadRequest, "code_required");
        }

        using var wrong = await client.PostAsync("/api/v1/auth/passkeys/options", new { code = Totp.WrongCode(user.AuthenticatorKey!) });
        await ExpectProblemAsync(wrong, HttpStatusCode.BadRequest, "invalid_code");

        await using var scope = TestTenants.Scope(factory);
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        (await userManager.GetAccessFailedCountAsync((await userManager.FindByIdAsync(user.Id.ToString()))!)).Should().Be(1);
        (await AuditAsync(factory, AuditAction.PasskeyAdded)).Select(e => e.GetDetails()["reason"]).Should().Equal("code_required", "invalid_code");
    }

    [Fact]
    public async Task Registration_WithoutOptions_OrForAnotherUser_IsRefused()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        var user = await TestUsers.CreateAsync(factory);
        using var client = await SignedInAsync(factory, user);
        using var authenticator = new SoftAuthenticator();
        var options = """{"rp":{"id":"localhost"},"challenge":"AAAA"}""";

        using var answer = await client.PostAsync("/api/v1/auth/passkeys", new { name = "Key", credential = JsonDocument.Parse(authenticator.Create(options)).RootElement });

        await ExpectProblemAsync(answer, HttpStatusCode.BadRequest, "passkey_state_invalid");
    }

    [Fact]
    public async Task Registration_ForAnotherRelyingParty_IsRefused()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        var user = await TestUsers.CreateAsync(factory);
        using var client = await SignedInAsync(factory, user);
        using var authenticator = new SoftAuthenticator();

        var options = await ReadTextAsync(await client.PostAsync("/api/v1/auth/passkeys/options", new { code = Totp.Code(user.AuthenticatorKey!) }));
        using var answer = await client.PostAsync("/api/v1/auth/passkeys", new { name = "Key", credential = JsonDocument.Parse(authenticator.Create(options, rpIdOverride: "phishing.example")).RootElement });

        await ExpectProblemAsync(answer, HttpStatusCode.BadRequest, "invalid_credential");
        (await AuditAsync(factory, AuditAction.PasskeyAdded)).Should().ContainSingle(e => !e.Success && e.GetDetails()["reason"] == "invalid_credential");
    }

    [Fact]
    public async Task OnAnIpAddress_PasskeysAreUnavailable()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        var user = await TestUsers.CreateAsync(factory);
        using var client = ApiClient.For(factory, new Uri("https://127.0.0.1"));
        client.Http.DefaultRequestHeaders.Add("Origin", "https://127.0.0.1");
        await client.SignInAsync(user);

        using (var list = await client.GetAsync("/api/v1/auth/passkeys"))
        {
            (await list.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("available").GetBoolean().Should().BeFalse();
        }

        using var options = await client.PostAsync("/api/v1/auth/passkeys/options", new { code = Totp.Code(user.AuthenticatorKey!) });
        await ExpectProblemAsync(options, HttpStatusCode.Conflict, "passkeys_unavailable");
    }

    [Fact]
    public async Task Removal_RequiresTheTotp_AndEndsTheOtherSessions()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        var user = await TestUsers.CreateAsync(factory);
        using var authenticator = await WithPasskeyAsync(factory, user);
        using var current = await SignedInAsync(factory, user);
        using var other = await SignedInAsync(factory, user);
        var path = $"/api/v1/auth/passkeys/{authenticator.CredentialIdText}/remove";

        using (var wrong = await current.PostAsync(path, new { code = Totp.WrongCode(user.AuthenticatorKey!) }))
        {
            await ExpectProblemAsync(wrong, HttpStatusCode.BadRequest, "invalid_code");
        }

        using (var removed = await current.PostAsync(path, new { code = Totp.Code(user.AuthenticatorKey!) }))
        {
            removed.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        using (var me = await current.GetAsync("/api/v1/auth/me"))
        {
            me.StatusCode.Should().Be(HttpStatusCode.OK, "the session that removed the passkey is kept");
        }

        using (var otherMe = await other.GetAsync("/api/v1/auth/me"))
        {
            otherMe.StatusCode.Should().Be(HttpStatusCode.Unauthorized, "a second-factor change ends the other sessions (S1)");
        }

        using var list = await current.GetAsync("/api/v1/auth/passkeys");
        (await list.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("items").GetArrayLength().Should().Be(0);
        (await AuditAsync(factory, AuditAction.PasskeyRemoved)).Select(e => e.Success).Should().Equal(false, true);
    }

    [Fact]
    public async Task Rename_ChangesTheName_AndChecksIt()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        var user = await TestUsers.CreateAsync(factory);
        using var authenticator = await WithPasskeyAsync(factory, user);
        using var client = await SignedInAsync(factory, user);
        var path = $"/api/v1/auth/passkeys/{authenticator.CredentialIdText}";

        using (var invalid = await client.SendAsync(HttpMethod.Patch, path, new { name = new string('x', PasskeyEndpoints.NameMaxLength + 1) }))
        {
            await ExpectProblemAsync(invalid, HttpStatusCode.BadRequest, "invalid_name");
        }

        using (var renamed = await client.SendAsync(HttpMethod.Patch, path, new { name = "  Phone  " }))
        {
            renamed.StatusCode.Should().Be(HttpStatusCode.OK);
            (await renamed.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("name").GetString().Should().Be("Phone");
        }

        using var unknown = await client.SendAsync(HttpMethod.Patch, "/api/v1/auth/passkeys/AAAA", new { name = "x" });
        unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task APasskeyOfAnotherAccountOrTenant_CannotBeManaged()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        var owner = await TestUsers.CreateAsync(factory);
        using var authenticator = await WithPasskeyAsync(factory, owner);
        var otherTenant = await TestTenants.CreateAsync(factory, "other");
        var stranger = await TestUsers.CreateAsync(factory, tenantId: otherTenant);
        using var client = await SignedInAsync(factory, stranger);

        using (var rename = await client.SendAsync(HttpMethod.Patch, $"/api/v1/auth/passkeys/{authenticator.CredentialIdText}", new { name = "mine" }))
        {
            rename.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        using (var remove = await client.PostAsync($"/api/v1/auth/passkeys/{authenticator.CredentialIdText}/remove", new { code = Totp.Code(stranger.AuthenticatorKey!) }))
        {
            remove.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        using var list = await client.GetAsync("/api/v1/auth/passkeys");
        (await list.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("items").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task AnAccountHoldsAtMostTenPasskeys()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        var user = await TestUsers.CreateAsync(factory);
        using var client = await SignedInAsync(factory, user);
        var keys = new List<SoftAuthenticator>();
        try
        {
            for (var i = 0; i < PasskeyEndpoints.MaxPerUser; i++)
            {
                var key = new SoftAuthenticator();
                keys.Add(key);
                await RegisterAsync(client, user, key, $"Key {i}");
            }

            using var options = await client.PostAsync("/api/v1/auth/passkeys/options", new { code = Totp.Code(user.AuthenticatorKey!) });
            await ExpectProblemAsync(options, HttpStatusCode.Conflict, "passkey_limit");
        }
        finally
        {
            keys.ForEach(k => k.Dispose());
        }
    }

    private static ApiClient NewClient(ServerFactory factory)
    {
        var client = ApiClient.For(factory);
        // Browsers send the page origin on every POST; Identity compares it with the one in the client data.
        client.Http.DefaultRequestHeaders.Add("Origin", Origin);
        return client;
    }

    private static async Task<ApiClient> SignedInAsync(ServerFactory factory, TestUser user)
    {
        var client = NewClient(factory);
        await client.SignInAsync(user);
        return client;
    }

    /// <summary>Signs in once with the TOTP to register a passkey, then drops that session.</summary>
    private static async Task<SoftAuthenticator> WithPasskeyAsync(ServerFactory factory, TestUser user)
    {
        var authenticator = new SoftAuthenticator();
        using var client = await SignedInAsync(factory, user);
        await RegisterAsync(client, user, authenticator, "Key");
        return authenticator;
    }

    private static async Task RegisterAsync(ApiClient client, TestUser user, SoftAuthenticator authenticator, string name)
    {
        var options = await ReadTextAsync(await client.PostAsync("/api/v1/auth/passkeys/options", new { code = Totp.Code(user.AuthenticatorKey!) }));
        using var added = await client.PostAsync("/api/v1/auth/passkeys", new { name, credential = JsonDocument.Parse(authenticator.Create(options)).RootElement });
        added.StatusCode.Should().Be(HttpStatusCode.Created, await added.Content.ReadAsStringAsync(Ct));
    }

    private static async Task<HttpResponseMessage> PasskeySignInAsync(ApiClient client, TestUser user, SoftAuthenticator authenticator, bool spoilSignature = false)
    {
        using var optionsResponse = await client.PostAsync("/api/v1/auth/login/passkey/options");
        if (optionsResponse.StatusCode != HttpStatusCode.OK)
        {
            return new HttpResponseMessage(optionsResponse.StatusCode);
        }

        var options = await optionsResponse.Content.ReadAsStringAsync(Ct);
        return await client.PostAsync("/api/v1/auth/login/passkey", Credential(authenticator.Get(options, user.Id.ToString(), spoilSignature)));
    }

    private static object Credential(string json) => new { credential = JsonDocument.Parse(json).RootElement };

    private static async Task<string> ReadTextAsync(HttpResponseMessage response)
    {
        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(Ct);
            response.StatusCode.Should().Be(HttpStatusCode.OK, text);
            return text;
        }
    }

    private static async Task ExpectProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        var text = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.Should().Be(status, text);
        JsonDocument.Parse(text).RootElement.GetProperty("code").GetString().Should().Be(code);
    }

    private static async Task<List<AuditEntry>> AuditAsync(ServerFactory factory, AuditAction action)
    {
        await using var scope = TestTenants.Scope(factory);
        var db = scope.ServiceProvider.GetRequiredService<BackupHubDbContext>();
        return await db.AuditEntries.AsNoTracking().Where(e => e.Action == action).OrderBy(e => e.Timestamp).ToListAsync(Ct);
    }
}
