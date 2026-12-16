using System.Net;
using System.Text.Json;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Security;
using BackupHub.Infrastructure.Identity;
using BackupHub.Server.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using static BackupHub.Server.IntegrationTests.Infrastructure.JobTestKit;

namespace BackupHub.Server.IntegrationTests;

/// <summary>
/// Sub-step 10c-2: administrators invite accounts by activation link, change their role, disable them and reset
/// their second factor, always with their current TOTP code and an audit entry, never on their own account (S1, S7).
/// </summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class UserManagementTests(PostgresFixture postgres)
{
    private const string NewPassword = "a brand new long password";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Many sign-in steps per test: the per-IP limit of the sign-in endpoints is raised.</summary>
    private Task<ServerFactory> StartServerAsync() =>
        StartAsync(postgres, new Dictionary<string, string?> { ["BackupHub:Auth:RateLimitPermitLimit"] = "1000" });

    private static ApiClient Anonymous(ServerFactory factory) => ApiClient.ForUrl(new Uri($"http://127.0.0.1:{factory.HttpPort}"));

    private static async Task<(Guid Id, string Token)> InviteAsync(ApiClient admin, string userName, string role = Roles.Viewer)
    {
        using var response = await admin.PostAsync("/api/v1/users", new { userName, displayName = "Camille", role, code = admin.Code() });
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        var json = await JsonOf(response);
        return (json.GetProperty("user").GetProperty("id").GetGuid(), json.GetProperty("token").GetString()!);
    }

    /// <summary>Activates the link, then enrols TOTP; returns the signed-in client and the account.</summary>
    private static async Task<(ApiClient Client, TestUser User)> ActivateAsync(ServerFactory factory, Guid id, string userName, string token)
    {
        var client = Anonymous(factory);
        using (var activation = await client.PostAsync("/api/v1/activation", new { token, password = NewPassword }))
        {
            activation.StatusCode.Should().Be(HttpStatusCode.OK);
            (await JsonOf(activation)).GetProperty("status").GetString().Should().Be("twoFactorEnrollmentRequired");
        }

        using var setup = await client.PostAsync("/api/v1/auth/2fa/setup");
        var key = (await JsonOf(setup)).GetProperty("sharedKey").GetString()!.Replace(" ", string.Empty, StringComparison.Ordinal).ToUpperInvariant();
        using (var verify = await client.PostAsync("/api/v1/auth/2fa/verify", new { code = Totp.Code(key) }))
        {
            verify.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        return (client, new TestUser(id, userName, NewPassword, key, []));
    }

    private static async Task<JsonElement> UserAsync(ApiClient admin, Guid id)
    {
        using var list = await admin.GetAsync("/api/v1/users");
        list.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await JsonOf(list)).EnumerateArray().Single(u => u.GetProperty("id").GetGuid() == id);
    }

    [Fact]
    public async Task AnInvitedViewer_ChoosesTheirPassword_EnrolsTotp_AndCanOnlyRead()
    {
        await using var factory = await StartServerAsync();
        var (admin, adminUser) = await SignedInAsync(factory);
        using var _ = admin;

        var (id, token) = await InviteAsync(admin, "camille");
        var pending = await UserAsync(admin, id);
        pending.GetProperty("status").GetString().Should().Be("pending");
        pending.GetProperty("role").GetString().Should().Be(Roles.Viewer);
        pending.GetProperty("activationExpiresAt").GetDateTimeOffset().Should().BeCloseTo(DateTimeOffset.UtcNow.AddHours(48), TimeSpan.FromMinutes(5));
        (await UserAsync(admin, adminUser.Id)).GetProperty("isSelf").GetBoolean().Should().BeTrue();

        // Only the hash is stored; the link names the account without being signed in.
        await using (var scope = TestTenants.Scope(factory))
        {
            var stored = await scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().FindByIdAsync(id.ToString());
            stored!.ActivationTokenHash.Should().NotBe(token).And.HaveLength(64);
            stored.PasswordHash.Should().BeNull();
        }

        using var anonymous = Anonymous(factory);
        using (var check = await anonymous.PostAsync("/api/v1/activation/check", new { token }))
        {
            check.StatusCode.Should().Be(HttpStatusCode.OK);
            (await JsonOf(check)).GetProperty("userName").GetString().Should().Be("camille");
        }

        var (viewer, user) = await ActivateAsync(factory, id, "camille", token);
        using var __ = viewer;
        (await UserAsync(admin, id)).GetProperty("status").GetString().Should().Be("active");
        (await viewer.GetAsync("/api/v1/agents")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await viewer.GetAsync("/api/v1/users")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await viewer.PostAsync("/api/v1/agent-groups", new { name = "x" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // The link is used up; signing in again works with the chosen password and the enrolled authenticator.
        (await anonymous.PostAsync("/api/v1/activation/check", new { token })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        using var again = Anonymous(factory);
        await again.SignInAsync(user);

        var invited = (await AuditAsync(factory, AuditAction.UserInvited)).Single();
        invited.Success.Should().BeTrue();
        invited.UserId.Should().Be(adminUser.Id);
        invited.Target.Should().Be("camille");
        invited.GetDetails()["role"].Should().Be(Roles.Viewer);
        invited.Details.Should().NotContain(token);
        (await AuditAsync(factory, AuditAction.UserActivated)).Single().UserId.Should().Be(id);
        factory.Logs.AllMessages.Should().NotContain(m => m.Contains(token, StringComparison.Ordinal) || m.Contains(NewPassword, StringComparison.Ordinal));
    }

    [Fact]
    public async Task UnknownExpiredOrMalformedLinks_AreRefusedAlike_AndAShortPasswordKeepsTheLink()
    {
        await using var factory = await StartServerAsync();
        var (admin, _) = await SignedInAsync(factory);
        using var _ = admin;
        var (id, token) = await InviteAsync(admin, "dominique");
        using var anonymous = Anonymous(factory);

        foreach (var wrong in new[] { "unknown-token-AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", "../../etc", new string('a', 300), string.Empty })
        {
            using var response = await anonymous.PostAsync("/api/v1/activation", new { token = wrong, password = NewPassword });
            response.StatusCode.Should().Be(HttpStatusCode.NotFound, wrong);
            (await CodeOf(response)).Should().Be("invalid_link");
        }

        using (var tooShort = await anonymous.PostAsync("/api/v1/activation", new { token, password = "short" }))
        {
            tooShort.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await JsonOf(tooShort)).GetProperty("errors").TryGetProperty("PasswordTooShort", out var _).Should().BeTrue();
        }

        (await anonymous.PostAsync("/api/v1/activation/check", new { token })).StatusCode.Should().Be(HttpStatusCode.OK);

        await using (var scope = TestTenants.Scope(factory))
        {
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = await userManager.FindByIdAsync(id.ToString());
            user!.ActivationExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
            await userManager.UpdateAsync(user);
        }

        using (var expired = await anonymous.PostAsync("/api/v1/activation", new { token, password = NewPassword }))
        {
            expired.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await CodeOf(expired)).Should().Be("invalid_link");
        }

        (await AuditAsync(factory, AuditAction.UserActivated)).Should().ContainSingle(e => !e.Success && e.GetDetails()["reason"] == "expired");

        // A new link replaces the expired one (pending accounts only).
        using var renewed = await admin.PostAsync($"/api/v1/users/{id}/activation", new { code = admin.Code() });
        renewed.StatusCode.Should().Be(HttpStatusCode.OK);
        var newToken = (await JsonOf(renewed)).GetProperty("token").GetString()!;
        newToken.Should().NotBe(token);
        (await anonymous.PostAsync("/api/v1/activation/check", new { token = newToken })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await AuditAsync(factory, AuditAction.UserActivationRenewed)).Should().ContainSingle(e => e.Success);
    }

    [Fact]
    public async Task ChangingTheRole_EndsTheSessionsOfTheAccount_AndGrantsTheNewRole()
    {
        await using var factory = await StartServerAsync();
        var (admin, _) = await SignedInAsync(factory);
        var (viewer, viewerUser) = await SignedInAsync(factory, Roles.Viewer);
        using var _ = admin;
        using var __ = viewer;

        using (var response = await admin.SendAsync(HttpMethod.Put, $"/api/v1/users/{viewerUser.Id}/role", new { role = "Admin", code = admin.Code() }))
        {
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            (await JsonOf(response)).GetProperty("role").GetString().Should().Be(Roles.Admin);
        }

        (await viewer.GetAsync("/api/v1/agents")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using var promoted = Anonymous(factory);
        await promoted.SignInAsync(viewerUser);
        (await promoted.GetAsync("/api/v1/users")).StatusCode.Should().Be(HttpStatusCode.OK);

        var audit = (await AuditAsync(factory, AuditAction.UserRoleChanged)).Single();
        audit.GetDetails()["from"].Should().Be(Roles.Viewer);
        audit.GetDetails()["to"].Should().Be(Roles.Admin);
        audit.Target.Should().Be(viewerUser.UserName);

        (await admin.SendAsync(HttpMethod.Put, $"/api/v1/users/{viewerUser.Id}/role", new { role = "Owner", code = admin.Code() })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task ADisabledAccount_LosesItsSessions_CannotSignInByAnyStep_UntilEnabledAgain()
    {
        await using var factory = await StartServerAsync();
        var (admin, _) = await SignedInAsync(factory);
        var (viewer, viewerUser) = await SignedInAsync(factory, Roles.Viewer);
        using var _ = admin;
        using var __ = viewer;

        // Password accepted before the disable: the pending second step is refused afterwards too.
        using var pendingStep = Anonymous(factory);
        (await pendingStep.LoginAsync(viewerUser.UserName, viewerUser.Password)).StatusCode.Should().Be(HttpStatusCode.OK);

        using (var disable = await admin.PostAsync($"/api/v1/users/{viewerUser.Id}/disable", new { code = admin.Code() }))
        {
            disable.StatusCode.Should().Be(HttpStatusCode.OK);
            (await JsonOf(disable)).GetProperty("status").GetString().Should().Be("disabled");
        }

        (await viewer.GetAsync("/api/v1/agents")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await pendingStep.TotpAsync(Totp.Code(viewerUser.AuthenticatorKey!))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await pendingStep.RecoveryAsync(viewerUser.RecoveryCodes[0])).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // The right password learns that the account is disabled; a wrong one gets the usual answer.
        using var login = Anonymous(factory);
        using (var right = await login.LoginAsync(viewerUser.UserName, viewerUser.Password))
        {
            right.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await CodeOf(right)).Should().Be("account_disabled");
        }

        (await login.LoginAsync(viewerUser.UserName, "wrong password!")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        (await admin.PostAsync($"/api/v1/users/{viewerUser.Id}/enable", new { code = admin.Code() })).StatusCode.Should().Be(HttpStatusCode.OK);
        using var back = Anonymous(factory);
        await back.SignInAsync(viewerUser);
        (await back.GetAsync("/api/v1/agents")).StatusCode.Should().Be(HttpStatusCode.OK);

        (await AuditAsync(factory, AuditAction.UserDisabled)).Should().ContainSingle(e => e.Success && e.Target == viewerUser.UserName);
        (await AuditAsync(factory, AuditAction.UserEnabled)).Should().ContainSingle(e => e.Success);
        (await AuditAsync(factory, AuditAction.LoginFailed)).Should().Contain(e => e.GetDetails().GetValueOrDefault("reason") == "account_disabled");
    }

    [Fact]
    public async Task ResettingTheSecondFactor_RemovesItAndThePassword_AndIssuesANewActivationLink()
    {
        await using var factory = await StartServerAsync();
        var (admin, _) = await SignedInAsync(factory);
        var (other, otherUser) = await SignedInAsync(factory, Roles.Admin);
        using var _ = admin;
        using var __ = other;

        using var reset = await admin.PostAsync($"/api/v1/users/{otherUser.Id}/reset-2fa", new { code = admin.Code() });
        reset.StatusCode.Should().Be(HttpStatusCode.OK);
        reset.Headers.CacheControl!.NoStore.Should().BeTrue();
        var json = await JsonOf(reset);
        var token = json.GetProperty("token").GetString()!;
        json.GetProperty("user").GetProperty("status").GetString().Should().Be("pending");
        json.GetProperty("user").GetProperty("twoFactorEnabled").GetBoolean().Should().BeFalse();

        // Sessions end; the old password and recovery codes are worthless.
        (await other.GetAsync("/api/v1/agents")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using var oldPassword = Anonymous(factory);
        (await oldPassword.LoginAsync(otherUser.UserName, otherUser.Password)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        await using (var scope = TestTenants.Scope(factory))
        {
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var stored = await userManager.FindByIdAsync(otherUser.Id.ToString());
            (await userManager.CountRecoveryCodesAsync(stored!)).Should().Be(0);
            (await userManager.GetPasskeysAsync(stored!)).Should().BeEmpty();
        }

        // The person activates again, with a new authenticator, and keeps their role.
        var (client, user) = await ActivateAsync(factory, otherUser.Id, otherUser.UserName, token);
        using var ___ = client;
        user.AuthenticatorKey.Should().NotBe(otherUser.AuthenticatorKey);
        (await client.GetAsync("/api/v1/users")).StatusCode.Should().Be(HttpStatusCode.OK);

        var audit = (await AuditAsync(factory, AuditAction.UserTwoFactorReset)).Single();
        audit.Success.Should().BeTrue();
        audit.Details.Should().NotContain(token);

        // An activated account gets no new link.
        using var renew = await admin.PostAsync($"/api/v1/users/{otherUser.Id}/activation", new { code = admin.Code() });
        renew.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await CodeOf(renew)).Should().Be("not_pending");
    }

    [Theory]
    [InlineData("role")]
    [InlineData("disable")]
    [InlineData("reset-2fa")]
    public async Task AnAdministrator_CannotChangeTheirOwnAccount(string action)
    {
        await using var factory = await StartServerAsync();
        var (admin, adminUser) = await SignedInAsync(factory);
        using var _ = admin;

        using var response = action == "role"
            ? await admin.SendAsync(HttpMethod.Put, $"/api/v1/users/{adminUser.Id}/role", new { role = "Viewer", code = admin.Code() })
            : await admin.PostAsync($"/api/v1/users/{adminUser.Id}/{action}", new { code = admin.Code() });

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await CodeOf(response)).Should().Be("self");
        (await admin.GetAsync("/api/v1/users")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task EveryChange_AsksTheCurrentCode_AndWrongCodesLockTheAccount()
    {
        await using var factory = await StartServerAsync();
        var (admin, adminUser) = await SignedInAsync(factory);
        var target = await TestUsers.CreateAsync(factory, Roles.Viewer);
        using var _ = admin;

        (await admin.PostAsync("/api/v1/users", new { userName = "x", role = "Viewer" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await admin.PostAsync($"/api/v1/users/{target.Id}/disable", new { })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await AuditAsync(factory, AuditAction.UserDisabled)).Should().BeEmpty();

        for (var attempt = 0; attempt < 5; attempt++)
        {
            using var wrong = await admin.PostAsync($"/api/v1/users/{target.Id}/disable", new { code = Totp.WrongCode(adminUser.AuthenticatorKey!) });
            wrong.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await CodeOf(wrong)).Should().Be("invalid_code");
        }

        using var locked = await admin.PostAsync($"/api/v1/users/{target.Id}/disable", new { code = admin.Code() });
        locked.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await CodeOf(locked)).Should().Be("locked_out");
        (await AuditAsync(factory, AuditAction.UserDisabled)).Should().HaveCount(6).And.OnlyContain(e => !e.Success);

        (await AuditAsync(factory, AuditAction.UserInvited)).Should().BeEmpty();
    }

    [Fact]
    public async Task AccountsOfAnotherTenant_AreNeitherListedNorChanged()
    {
        await using var factory = await StartServerAsync();
        var (admin, _) = await SignedInAsync(factory);
        var otherTenant = await TestTenants.CreateAsync(factory, "other");
        var theirs = await TestUsers.CreateAsync(factory, Roles.Viewer, tenantId: otherTenant);
        using var _ = admin;

        using var list = await admin.GetAsync("/api/v1/users");
        (await JsonOf(list)).EnumerateArray().Should().NotContain(u => u.GetProperty("id").GetGuid() == theirs.Id);
        foreach (var action in new[] { "disable", "enable", "reset-2fa", "activation" })
        {
            (await admin.PostAsync($"/api/v1/users/{theirs.Id}/{action}", new { code = admin.Code() })).StatusCode.Should().Be(HttpStatusCode.NotFound, action);
        }

        (await admin.SendAsync(HttpMethod.Put, $"/api/v1/users/{theirs.Id}/role", new { role = "Admin", code = admin.Code() })).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // The invited account belongs to the administrator's tenant, whatever the request says.
        var (id, token) = await InviteAsync(admin, "eve");
        await using var scope = TestTenants.Scope(factory);
        var created = await scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().FindByIdAsync(id.ToString());
        created.Should().NotBeNull();
        token.Should().NotBeEmpty();
    }

    [Fact]
    public async Task ADuplicateUserName_IsRefused()
    {
        await using var factory = await StartServerAsync();
        var (admin, adminUser) = await SignedInAsync(factory);
        using var _ = admin;

        using var response = await admin.PostAsync("/api/v1/users", new { userName = adminUser.UserName, role = "Viewer", code = admin.Code() });
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await JsonOf(response)).GetProperty("errors").TryGetProperty("DuplicateUserName", out var _).Should().BeTrue();
        (await AuditAsync(factory, AuditAction.UserInvited)).Should().ContainSingle(e => !e.Success && e.GetDetails()["reason"] == "invalid");
    }

    [Fact]
    public async Task CriticalActions_AskTheCodeAgain_RevokeAndDestinationDeletion()
    {
        await using var factory = await StartServerAsync();
        var (admin, adminUser) = await SignedInAsync(factory);
        using var _ = admin;
        using var agent = await AgentAsync(factory);
        var destination = await DestinationAsync(admin);

        (await admin.PostAsync($"/api/v1/agents/{agent.AgentId}/revoke")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using (var wrong = await admin.PostAsync($"/api/v1/agents/{agent.AgentId}/revoke", new { code = Totp.WrongCode(adminUser.AuthenticatorKey!) }))
        {
            wrong.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await CodeOf(wrong)).Should().Be("invalid_code");
        }

        (await AuditAsync(factory, AuditAction.AgentRevoked)).Should().ContainSingle(e => !e.Success && e.GetDetails()["reason"] == "invalid_code");
        (await admin.PostAsync($"/api/v1/agents/{agent.AgentId}/revoke", new { code = admin.Code() })).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await admin.PostAsync($"/api/v1/destinations/{destination}/delete", new { })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using (var wrong = await admin.PostAsync($"/api/v1/destinations/{destination}/delete", new { code = Totp.WrongCode(adminUser.AuthenticatorKey!) }))
        {
            wrong.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        (await AuditAsync(factory, AuditAction.DestinationDeleted)).Should().ContainSingle(e => !e.Success && e.GetDetails()["reason"] == "invalid_code");
        (await admin.PostAsync($"/api/v1/destinations/{destination}/delete", new { code = admin.Code() })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await AuditAsync(factory, AuditAction.DestinationDeleted)).Should().Contain(e => e.Success);
    }
}
