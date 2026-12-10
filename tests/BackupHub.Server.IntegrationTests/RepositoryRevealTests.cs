using System.Net;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Security;
using BackupHub.Server.IntegrationTests.Infrastructure;
using static BackupHub.Server.IntegrationTests.Infrastructure.JobTestKit;

namespace BackupHub.Server.IntegrationTests;

/// <summary>
/// Phase 04, sub-step 04b: the password of a repository is shown again only with the administrator's current TOTP
/// code; wrong codes count towards the account lockout, and every attempt is audited without the password (S1, S5, S7).
/// </summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class RepositoryRevealTests(PostgresFixture postgres)
{
    private static async Task<(ServerFactory Factory, ApiClient Admin, TestUser User, Guid RepositoryId, string Password)> ArrangeAsync(PostgresFixture postgres)
    {
        var factory = await StartAsync(postgres);
        var (admin, user) = await SignedInAsync(factory);
        var agent = await AgentAsync(factory);
        var destination = await DestinationAsync(admin);
        var repository = (await JobAsync(admin, agent.AgentId, destination)).GetProperty("repository");
        agent.Dispose();
        return (factory, admin, user, repository.GetProperty("id").GetGuid(), repository.GetProperty("password").GetString()!);
    }

    [Fact]
    public async Task TheCurrentCode_RevealsThePassword_AndIsAudited()
    {
        var (factory, admin, user, id, password) = await ArrangeAsync(postgres);
        await using var _ = factory;
        using var __ = admin;

        using var response = await admin.PostAsync($"/api/v1/repositories/{id}/reveal", new { code = Totp.Code(user.AuthenticatorKey!) });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        (await JsonOf(response)).GetProperty("password").GetString().Should().Be(password);
        (await JsonOf(await admin.GetAsync("/api/v1/repositories")))[0].GetProperty("passwordRevealedAt").GetDateTimeOffset().Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));

        var audit = (await AuditAsync(factory, AuditAction.RepositoryPasswordRevealed)).Single();
        audit.Success.Should().BeTrue();
        audit.UserId.Should().Be(user.Id);
        audit.GetDetails()["repositoryId"].Should().Be(id.ToString());
        audit.Details.Should().NotContain(password);
        factory.Logs.AllMessages.Should().NotContain(m => m.Contains(password, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public async Task AMissingCode_IsRefused(string? code)
    {
        var (factory, admin, _, id, _) = await ArrangeAsync(postgres);
        await using var _ = factory;
        using var __ = admin;

        (await admin.PostAsync($"/api/v1/repositories/{id}/reveal", new { code })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await AuditAsync(factory, AuditAction.RepositoryPasswordRevealed)).Should().BeEmpty();
    }

    [Fact]
    public async Task AWrongCode_IsRefused_Audited_AndCountsTowardsTheLockout()
    {
        var (factory, admin, user, id, password) = await ArrangeAsync(postgres);
        await using var _ = factory;
        using var __ = admin;

        for (var attempt = 0; attempt < 5; attempt++)
        {
            using var wrong = await admin.PostAsync($"/api/v1/repositories/{id}/reveal", new { code = Totp.WrongCode(user.AuthenticatorKey!) });
            wrong.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await CodeOf(wrong)).Should().Be("invalid_code");
            (await wrong.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).Should().NotContain(password);
        }

        // Five failures lock the account (default lockout): even the right code is refused now.
        using var locked = await admin.PostAsync($"/api/v1/repositories/{id}/reveal", new { code = Totp.Code(user.AuthenticatorKey!) });
        locked.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await CodeOf(locked)).Should().Be("locked_out");

        var audit = await AuditAsync(factory, AuditAction.RepositoryPasswordRevealed);
        audit.Should().HaveCount(6).And.OnlyContain(e => !e.Success);
        audit.Select(e => e.GetDetails()["reason"]).Should().Equal("invalid_code", "invalid_code", "invalid_code", "invalid_code", "invalid_code", "locked_out");
    }

    [Fact]
    public async Task AnUnknownRepository_IsNotFound()
    {
        var (factory, admin, user, _, _) = await ArrangeAsync(postgres);
        await using var _ = factory;
        using var __ = admin;

        (await admin.PostAsync($"/api/v1/repositories/{Guid.NewGuid()}/reveal", new { code = Totp.Code(user.AuthenticatorKey!) })).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task AViewer_CannotReveal()
    {
        var (factory, admin, _, id, _) = await ArrangeAsync(postgres);
        await using var _ = factory;
        using var __ = admin;
        var (viewer, viewerUser) = await SignedInAsync(factory, Roles.Viewer);
        using var ___ = viewer;

        (await viewer.PostAsync($"/api/v1/repositories/{id}/reveal", new { code = Totp.Code(viewerUser.AuthenticatorKey!) })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await AuditAsync(factory, AuditAction.RepositoryPasswordRevealed)).Should().BeEmpty();
    }
}
