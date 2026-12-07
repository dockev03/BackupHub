using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using BackupHub.Application.Audit;
using BackupHub.Application.Tenants;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Security;
using BackupHub.Domain.Tenants;
using BackupHub.Infrastructure.Identity;
using BackupHub.Infrastructure.Persistence;
using BackupHub.Infrastructure.Tenants;
using BackupHub.Server.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;

namespace BackupHub.Server.IntegrationTests;

/// <summary>ADR-0014 / SECURITY.md S19: default tenant, closed-by-default access, isolation, per-tenant secrets.</summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class TenantIsolationTests(PostgresFixture postgres)
{
    private const string TokenMarker = "Initial setup token";
    private const string PreviousMigration = "20261207193512_AddBranding";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task DefaultTenant_ExistsFromTheFirstStart()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var client = factory.CreateClient();

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BackupHubDbContext>();
        var tenants = await db.Tenants.AsNoTracking().ToListAsync(Ct);

        tenants.Should().ContainSingle().Which.Id.Should().Be(Tenant.DefaultId);
    }

    [Fact]
    public async Task SetupAdministrator_AndTheirAuditEntries_BelongToTheDefaultTenant()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var client = ApiClient.For(factory);
        using (var status = await client.GetAsync("/api/v1/setup/status"))
        {
        }

        var message = factory.Logs.Messages.Single(m => m.Contains(TokenMarker, StringComparison.Ordinal));
        var token = message[(message.LastIndexOf(": ", StringComparison.Ordinal) + 2)..].Trim();
        using (var admin = await client.PostAsync("/api/v1/setup/admin", new { token, userName = "admin", password = TestUsers.DefaultPassword }))
        {
            admin.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BackupHubDbContext>();
        var users = await db.Users.IgnoreQueryFilters().AsNoTracking().ToListAsync(Ct);
        var audit = await db.AuditEntries.IgnoreQueryFilters().AsNoTracking().Where(e => e.Action == AuditAction.SetupCompleted).ToListAsync(Ct);

        users.Should().ContainSingle().Which.TenantId.Should().Be(Tenant.DefaultId);
        audit.Should().ContainSingle().Which.TenantId.Should().Be(Tenant.DefaultId);
    }

    [Fact]
    public async Task Migration_AttachesExistingUsersAndAuditToTheDefaultTenant_WithoutBypassingTheAppendOnlyTrigger()
    {
        var connectionString = await postgres.CreateDatabaseAsync(Ct);
        var userId = Guid.NewGuid();
        var auditId = Guid.NewGuid();
        await using (var db = NewContext(connectionString))
        {
            await db.GetService<IMigrator>().MigrateAsync(PreviousMigration, Ct);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "AspNetUsers" ("Id", "CreatedAt", "UserName", "NormalizedUserName", "EmailConfirmed", "PhoneNumberConfirmed", "TwoFactorEnabled", "LockoutEnabled", "AccessFailedCount")
                VALUES ({userId}, now(), 'legacy', 'LEGACY', false, false, false, true, 0)
                """, Ct);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "AuditEntries" ("Id", "Timestamp", "Action", "Success")
                VALUES ({auditId}, now(), 'LoginSucceeded', true)
                """, Ct);
        }

        await using (var db = NewContext(connectionString))
        {
            await db.Database.MigrateAsync(Ct);
        }

        await using (var db = NewContext(connectionString))
        {
            var user = await db.Users.IgnoreQueryFilters().AsNoTracking().SingleAsync(u => u.Id == userId, Ct);
            var entry = await db.AuditEntries.IgnoreQueryFilters().AsNoTracking().SingleAsync(e => e.Id == auditId, Ct);
            user.TenantId.Should().Be(Tenant.DefaultId);
            entry.TenantId.Should().Be(Tenant.DefaultId);

            // The trigger is intact: the migration neither dropped nor needed to bypass it.
            var update = async () => await db.Database.ExecuteSqlAsync($"""UPDATE "AuditEntries" SET "Success" = false WHERE "Id" = {auditId}""", Ct);
            await update.Should().ThrowAsync<PostgresException>();
        }
    }

    [Fact]
    public async Task AccessWithoutATenant_Throws()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var client = factory.CreateClient();

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BackupHubDbContext>();
        var tenant = scope.ServiceProvider.GetRequiredService<ITenantContext>();

        tenant.IsResolved.Should().BeFalse();
        var users = async () => await db.Users.ToListAsync(Ct);
        var audit = async () => await db.AuditEntries.ToListAsync(Ct);
        await users.Should().ThrowAsync<TenantNotResolvedException>();
        await audit.Should().ThrowAsync<TenantNotResolvedException>();
        var read = () => tenant.TenantId;
        read.Should().Throw<TenantNotResolvedException>();
    }

    [Fact]
    public async Task Users_AreIsolatedBetweenTenants()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var client = factory.CreateClient();
        var other = await TestTenants.CreateAsync(factory, "other");
        var inDefault = await TestUsers.CreateAsync(factory);
        var inOther = await TestUsers.CreateAsync(factory, tenantId: other);

        await using (var scope = TestTenants.Scope(factory))
        {
            var db = scope.ServiceProvider.GetRequiredService<BackupHubDbContext>();
            (await db.Users.Select(u => u.Id).ToListAsync(Ct)).Should().Equal(inDefault.Id);
            (await scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().FindByIdAsync(inOther.Id.ToString())).Should().BeNull();
        }

        await using (var scope = TestTenants.Scope(factory, other))
        {
            var db = scope.ServiceProvider.GetRequiredService<BackupHubDbContext>();
            (await db.Users.Select(u => u.Id).ToListAsync(Ct)).Should().Equal(inOther.Id);
        }
    }

    [Fact]
    public async Task Audit_IsIsolatedBetweenTenants_ExceptPlatformEventsShownToTheDefaultTenant()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var client = factory.CreateClient();
        var other = await TestTenants.CreateAsync(factory, "other");
        await WriteAuditAsync(factory, Tenant.DefaultId, AuditAction.Logout);
        await WriteAuditAsync(factory, other, AuditAction.LoginFailed);
        await WriteAuditAsync(factory, null, AuditAction.InsecureHttpStartup);

        (await ActionsAsync(factory, Tenant.DefaultId)).Should().BeEquivalentTo(new[] { AuditAction.Logout, AuditAction.InsecureHttpStartup });
        (await ActionsAsync(factory, other)).Should().BeEquivalentTo(new[] { AuditAction.LoginFailed });
    }

    [Fact]
    public async Task AuditEndpoint_ListsOnlyTheTenantOfTheSession()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        var other = await TestTenants.CreateAsync(factory, "other");
        var admin = await TestUsers.CreateAsync(factory);
        var otherAdmin = await TestUsers.CreateAsync(factory, tenantId: other);
        await WriteAuditAsync(factory, other, AuditAction.RecoveryCodesRegenerated);

        using var client = ApiClient.For(factory);
        await client.SignInAsync(admin);
        var mine = await client.Http.GetFromJsonAsync<PageBody>(new Uri("/api/v1/audit?pageSize=200", UriKind.Relative), Ct);
        using var otherClient = ApiClient.For(factory);
        await otherClient.SignInAsync(otherAdmin);
        var theirs = await otherClient.Http.GetFromJsonAsync<PageBody>(new Uri("/api/v1/audit?pageSize=200", UriKind.Relative), Ct);

        mine!.Items.Select(i => i.Action).Should().NotContain("RecoveryCodesRegenerated");
        mine.Items.Should().OnlyContain(i => i.UserName == null || i.UserName == admin.UserName);
        theirs!.Items.Select(i => i.Action).Should().Contain("RecoveryCodesRegenerated").And.Contain("LoginSucceeded");
        theirs.Items.Should().OnlyContain(i => i.UserName == null || i.UserName == otherAdmin.UserName);
    }

    [Fact]
    public async Task SignIn_ThenSession_CarryTheTenantOfTheAccount()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        var other = await TestTenants.CreateAsync(factory, "other");
        var user = await TestUsers.CreateAsync(factory, tenantId: other);
        using var client = ApiClient.For(factory);

        await client.SignInAsync(user);

        // Security stamp revalidation, run on every request, rebuilds the principal: the session keeps working.
        for (var i = 0; i < 2; i++)
        {
            using var me = await client.GetAsync("/api/v1/auth/me");
            me.StatusCode.Should().Be(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task EntityOfAnotherTenant_IsRefused()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var client = factory.CreateClient();
        var other = await TestTenants.CreateAsync(factory, "other");

        await using var scope = TestTenants.Scope(factory);
        var db = scope.ServiceProvider.GetRequiredService<BackupHubDbContext>();
        db.Users.Add(new ApplicationUser { UserName = "intruder", NormalizedUserName = "INTRUDER", CreatedAt = DateTimeOffset.UtcNow, TenantId = other });

        var save = async () => await db.SaveChangesAsync(Ct);
        await save.Should().ThrowAsync<TenantViolationException>();
    }

    [Fact]
    public async Task TenantId_CannotBeChanged()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var client = factory.CreateClient();
        var other = await TestTenants.CreateAsync(factory, "other");
        var user = await TestUsers.CreateAsync(factory);

        await using var scope = TestTenants.Scope(factory);
        var db = scope.ServiceProvider.GetRequiredService<BackupHubDbContext>();
        var entity = await db.Users.SingleAsync(u => u.Id == user.Id, Ct);
        entity.TenantId = other;

        var save = async () => await db.SaveChangesAsync(Ct);
        await save.Should().ThrowAsync<TenantViolationException>();
    }

    [Fact]
    public async Task NewEntity_TakesTheTenantOfTheContext()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var client = factory.CreateClient();
        var other = await TestTenants.CreateAsync(factory, "other");

        var user = await TestUsers.CreateAsync(factory, tenantId: other);

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BackupHubDbContext>();
        (await db.Users.IgnoreQueryFilters().AsNoTracking().SingleAsync(u => u.Id == user.Id, Ct)).TenantId.Should().Be(other);
    }

    [Fact]
    public async Task TenantOfAScope_CannotChange()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var client = factory.CreateClient();
        var other = await TestTenants.CreateAsync(factory, "other");

        await using var scope = TestTenants.Scope(factory);
        var enter = () => scope.ServiceProvider.GetRequiredService<ITenantScope>().Enter(other);

        enter.Should().Throw<TenantViolationException>();
    }

    [Fact]
    public async Task Secret_ProtectedForOneTenant_CannotBeReadByAnother()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var client = factory.CreateClient();
        var other = await TestTenants.CreateAsync(factory, "other");

        string protectedValue;
        await using (var scope = TestTenants.Scope(factory))
        {
            protectedValue = scope.ServiceProvider.GetRequiredService<ITenantDataProtector>().Protect("restic", "s3cret");
            protectedValue.Should().NotContain("s3cret");
            scope.ServiceProvider.GetRequiredService<ITenantDataProtector>().Unprotect("restic", protectedValue).Should().Be("s3cret");
        }

        await using var otherScope = TestTenants.Scope(factory, other);
        var unprotect = () => otherScope.ServiceProvider.GetRequiredService<ITenantDataProtector>().Unprotect("restic", protectedValue);
        unprotect.Should().Throw<System.Security.Cryptography.CryptographicException>();
    }

    [Fact]
    public async Task Secret_WithoutATenant_CannotBeProtected()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var client = factory.CreateClient();

        await using var scope = factory.Services.CreateAsyncScope();
        var protect = () => scope.ServiceProvider.GetRequiredService<ITenantDataProtector>().Protect("restic", "s3cret");

        protect.Should().Throw<TenantNotResolvedException>();
    }

    [Fact]
    public async Task SessionWithoutTenantClaim_IsRefused()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        var user = await TestUsers.CreateAsync(factory);
        // No cookie jar: the renewed cookie of the first answer must not replace the forged one in the second call.
        using var client = factory.CreateDefaultClient(factory.ClientOptions.BaseAddress);

        // A session cookie issued before the tenant claim existed: same account, valid stamp, no tenant claim.
        string cookieName;
        string withClaim;
        string withoutClaim;
        await using (var scope = TestTenants.Scope(factory))
        {
            var signIn = scope.ServiceProvider.GetRequiredService<SignInManager<ApplicationUser>>();
            var account = await signIn.UserManager.FindByIdAsync(user.Id.ToString());
            var principal = await signIn.CreateUserPrincipalAsync(account!);
            var identity = (ClaimsIdentity)principal.Identity!;
            identity.AddClaim(new Claim("amr", "mfa"));
            var options = scope.ServiceProvider.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(IdentityConstants.ApplicationScheme);
            cookieName = options.Cookie.Name!;
            var properties = new AuthenticationProperties { IssuedUtc = DateTimeOffset.UtcNow, ExpiresUtc = DateTimeOffset.UtcNow.AddHours(1) };
            withClaim = options.TicketDataFormat.Protect(new AuthenticationTicket(principal, properties, IdentityConstants.ApplicationScheme));
            identity.RemoveClaim(identity.FindFirst(TenantClaims.Type));
            withoutClaim = options.TicketDataFormat.Protect(new AuthenticationTicket(principal, properties, IdentityConstants.ApplicationScheme));
        }

        using var accepted = await MeAsync(client, cookieName, withClaim);
        using var refused = await MeAsync(client, cookieName, withoutClaim);
        accepted.StatusCode.Should().Be(HttpStatusCode.OK);
        refused.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    private static Task<HttpResponseMessage> MeAsync(HttpClient client, string cookieName, string cookieValue)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/api/v1/auth/me", UriKind.Relative));
        request.Headers.Add("Cookie", $"{cookieName}={cookieValue}");
        return client.SendAsync(request, Ct);
    }

    private static BackupHubDbContext NewContext(string connectionString)
    {
        var options = new DbContextOptionsBuilder<BackupHubDbContext>().UseNpgsql(connectionString).Options;
        return new BackupHubDbContext(options, new UnresolvedTenantContext());
    }

    private static async Task WriteAuditAsync(ServerFactory factory, Guid? tenantId, AuditAction action)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        if (tenantId is { } id)
        {
            scope.ServiceProvider.GetRequiredService<ITenantScope>().Enter(id);
        }

        await scope.ServiceProvider.GetRequiredService<IAuditLog>().WriteAsync(new AuditEvent(action, true), Ct);
    }

    private static async Task<List<AuditAction>> ActionsAsync(ServerFactory factory, Guid tenantId)
    {
        await using var scope = TestTenants.Scope(factory, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<BackupHubDbContext>();
        return await db.AuditEntries.AsNoTracking().Select(e => e.Action).ToListAsync(Ct);
    }

    private sealed record PageBody(IReadOnlyList<EntryBody> Items);

    private sealed record EntryBody(string Action, string? UserName);
}
