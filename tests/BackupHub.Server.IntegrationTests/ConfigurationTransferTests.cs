using System.Net;
using System.Text.Json;
using BackupHub.Application.Tenants;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Security;
using BackupHub.Infrastructure.Configuration;
using BackupHub.Infrastructure.Jobs;
using BackupHub.Infrastructure.Persistence;
using BackupHub.Server.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static BackupHub.Server.IntegrationTests.Infrastructure.JobTestKit;

namespace BackupHub.Server.IntegrationTests;

/// <summary>
/// Phase 10, sub-step 10a-2 (F45): encrypted export and import of the configuration. Administrators only; the TOTP
/// code is asked again to export the secrets and to import; an import is all or nothing and applies only the
/// differences that were previewed; nothing of the passphrase or the content reaches the audit log or the logs (S7, S19).
/// </summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class ConfigurationTransferTests(PostgresFixture postgres)
{
    private const string Passphrase = "correct horse battery staple";
    private const string ChannelUrl = "https://hooks.example.test/backup-secret-path";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A source configuration: an agent, a destination, a job (and its repository), a group, a channel and a rule.</summary>
    private static async Task<(ServerFactory Factory, ApiClient Admin, TestUser User, Guid AgentId, string RepositoryPassword)> ArrangeAsync(PostgresFixture postgres)
    {
        var factory = await StartAsync(postgres);
        var (admin, user) = await SignedInAsync(factory);
        using var agent = await AgentAsync(factory);
        var destination = await DestinationAsync(admin);
        var job = await JobAsync(admin, agent.AgentId, destination);
        using (var group = await admin.PostAsync("/api/v1/agent-groups", new { name = "Production", color = "blue" }))
        {
            group.StatusCode.Should().Be(HttpStatusCode.Created);
        }

        using var channel = await admin.PostAsync("/api/v1/notifications/channels", new { type = "webhook", name = "Ops", url = ChannelUrl });
        channel.StatusCode.Should().Be(HttpStatusCode.Created);
        var channelId = (await JsonOf(channel)).GetProperty("id").GetGuid();
        using (var rule = await admin.PostAsync("/api/v1/notifications/rules", new { name = "Failures", @event = "runFailed", channelId }))
        {
            rule.StatusCode.Should().Be(HttpStatusCode.Created);
        }

        return (factory, admin, user, agent.AgentId, job.GetProperty("repository").GetProperty("password").GetString()!);
    }

    private static async Task<byte[]> ExportAsync(ApiClient admin, TestUser user, bool includeSecrets = true)
    {
        using var response = await admin.PostAsync("/api/v1/configuration/export", new { passphrase = Passphrase, includeSecrets, code = includeSecrets ? Totp.Code(user.AuthenticatorKey!) : null });
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/octet-stream");
        return await response.Content.ReadAsByteArrayAsync(Ct);
    }

    private static Task<HttpResponseMessage> PreviewAsync(ApiClient admin, byte[] file, string mode = "merge", object? agentMap = null, string passphrase = Passphrase) =>
        admin.PostAsync("/api/v1/configuration/import/preview", new { file = Convert.ToBase64String(file), passphrase, mode, agentMap });

    private static Task<HttpResponseMessage> ImportAsync(ApiClient admin, TestUser user, byte[] file, string? fingerprint, string mode = "merge", object? agentMap = null) =>
        admin.PostAsync("/api/v1/configuration/import", new { file = Convert.ToBase64String(file), passphrase = Passphrase, mode, agentMap, code = Totp.Code(user.AuthenticatorKey!), fingerprint });

    private static int Count(JsonElement preview, string name) => preview.GetProperty("counts").GetProperty(name).GetInt32();

    private static async Task<List<string>> NamesAsync(ApiClient client, string path)
    {
        var list = await JsonOf(await client.GetAsync(path));
        return [.. list.EnumerateArray().Select(e => e.GetProperty("name").GetString()!).Order(StringComparer.Ordinal)];
    }

    [Fact]
    public async Task AnExport_ImportedOnAFreshTenant_GivesTheSameConfiguration()
    {
        var (factory, admin, user, sourceAgent, repositoryPassword) = await ArrangeAsync(postgres);
        await using var _ = factory;
        using var __ = admin;
        var file = await ExportAsync(admin, user);
        file.AsSpan().IndexOf("Production"u8).Should().Be(-1, "the content is encrypted");

        var fresh = await TestTenants.CreateAsync(factory, "fresh");
        var (target, targetUser) = await SignedInAsync(factory, tenantId: fresh);
        using var ___ = target;
        using var targetAgent = await AgentAsync(factory, tenantId: fresh);
        var agentMap = new Dictionary<string, Guid> { [sourceAgent.ToString()] = targetAgent.AgentId };

        using var preview = await PreviewAsync(target, file, agentMap: agentMap);
        preview.StatusCode.Should().Be(HttpStatusCode.OK);
        var differences = await JsonOf(preview);
        differences.GetProperty("canApply").GetBoolean().Should().BeTrue(differences.GetProperty("items").ToString());
        Count(differences, "conflicts").Should().Be(0);
        Count(differences, "added").Should().BeGreaterThanOrEqualTo(6);
        (await NamesAsync(target, "/api/v1/jobs")).Should().BeEmpty("a preview writes nothing");

        using var imported = await ImportAsync(target, targetUser, file, differences.GetProperty("fingerprint").GetString(), agentMap: agentMap);
        imported.StatusCode.Should().Be(HttpStatusCode.OK);

        (await NamesAsync(target, "/api/v1/jobs")).Should().Equal(await NamesAsync(admin, "/api/v1/jobs"));
        (await NamesAsync(target, "/api/v1/destinations")).Should().Equal(await NamesAsync(admin, "/api/v1/destinations"));
        (await NamesAsync(target, "/api/v1/agent-groups")).Should().Equal(await NamesAsync(admin, "/api/v1/agent-groups"));
        (await NamesAsync(target, "/api/v1/notifications/rules")).Should().Equal(await NamesAsync(admin, "/api/v1/notifications/rules"));
        var job = (await JsonOf(await target.GetAsync("/api/v1/jobs")))[0];
        job.GetProperty("agentId").GetGuid().Should().Be(targetAgent.AgentId);

        // The repository keeps its restic password: the imported jobs reach the existing backups.
        var repository = (await JsonOf(await target.GetAsync("/api/v1/repositories")))[0];
        using var reveal = await target.PostAsync($"/api/v1/repositories/{repository.GetProperty("id").GetGuid()}/reveal", new { code = Totp.Code(targetUser.AuthenticatorKey!) });
        (await JsonOf(reveal)).GetProperty("password").GetString().Should().Be(repositoryPassword);

        // Imported again: nothing left to change.
        var again = await JsonOf(await PreviewAsync(target, file, agentMap: agentMap));
        Count(again, "added").Should().Be(0);
        Count(again, "updated").Should().Be(0);

        // The source tenant is untouched (S19).
        (await NamesAsync(admin, "/api/v1/jobs")).Should().ContainSingle();

        var audit = (await AuditAsync(factory, AuditAction.ConfigurationImported, fresh)).Single();
        audit.Success.Should().BeTrue();
        audit.GetDetails()["mode"].Should().Be("merge");
        foreach (var secret in new[] { Passphrase, repositoryPassword, ChannelUrl, ClientSecret, RefreshToken })
        {
            audit.Details.Should().NotContain(secret);
            factory.Logs.AllMessages.Should().NotContain(m => m.Contains(secret, StringComparison.Ordinal));
        }

        var exported = (await AuditAsync(factory, AuditAction.ConfigurationExported)).Single();
        exported.GetDetails()["includesSecrets"].Should().Be("true");
        exported.GetDetails()["job"].Should().Be("1");
        (await AuditAsync(factory, AuditAction.ConfigurationImportPreviewed, fresh)).Should().HaveCount(2);
    }

    [Fact]
    public async Task WithoutSecrets_TheCodeIsNotAsked_AndNoSecretIsInTheFile()
    {
        var (factory, admin, user, _, repositoryPassword) = await ArrangeAsync(postgres);
        await using var _ = factory;
        using var __ = admin;

        var file = await ExportAsync(admin, user, includeSecrets: false);

        // Decrypted, the content still holds no secret.
        var content = System.Text.Encoding.UTF8.GetString(ConfigurationFileCodec.Decrypt(file, Passphrase, out var header));
        header.IncludesSecrets.Should().BeFalse();
        content.Should().Contain("Documents");
        foreach (var secret in new[] { repositoryPassword, ChannelUrl, ClientSecret, RefreshToken, AccessToken })
        {
            content.Should().NotContain(secret);
        }
    }

    [Fact]
    public async Task ExportingTheSecrets_AsksTheCode_AndAWrongCodeIsAudited()
    {
        var (factory, admin, user, _, _) = await ArrangeAsync(postgres);
        await using var _ = factory;
        using var __ = admin;

        (await admin.PostAsync("/api/v1/configuration/export", new { passphrase = Passphrase, includeSecrets = true })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var wrong = await admin.PostAsync("/api/v1/configuration/export", new { passphrase = Passphrase, includeSecrets = true, code = Totp.WrongCode(user.AuthenticatorKey!) });
        wrong.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await CodeOf(wrong)).Should().Be("invalid_code");

        var audit = (await AuditAsync(factory, AuditAction.ConfigurationExported)).Single();
        audit.Success.Should().BeFalse();
        audit.GetDetails()["reason"].Should().Be("invalid_code");
    }

    [Fact]
    public async Task AShortPassphrase_IsRefused()
    {
        var (factory, admin, user, _, _) = await ArrangeAsync(postgres);
        await using var _ = factory;
        using var __ = admin;

        using var response = await admin.PostAsync("/api/v1/configuration/export", new { passphrase = "short", includeSecrets = false });
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await JsonOf(response)).GetProperty("errors").EnumerateObject().Select(p => p.Name).Should().Contain("passphrase");
    }

    [Fact]
    public async Task AWrongPassphrase_AndAnAlteredFile_GiveTheSameAnswer()
    {
        var (factory, admin, user, _, _) = await ArrangeAsync(postgres);
        await using var _ = factory;
        using var __ = admin;
        var file = await ExportAsync(admin, user, includeSecrets: false);
        var altered = (byte[])file.Clone();
        altered[^20] ^= 0x01;

        using var wrongPassphrase = await PreviewAsync(admin, file, passphrase: "another passphrase entirely");
        using var alteredFile = await PreviewAsync(admin, altered);

        wrongPassphrase.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        alteredFile.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await CodeOf(wrongPassphrase)).Should().Be("invalid_file_or_passphrase");
        (await CodeOf(alteredFile)).Should().Be("invalid_file_or_passphrase");
        (await CodeOf(await PreviewAsync(admin, "not a configuration file"u8.ToArray()))).Should().Be("invalid_file");
    }

    [Fact]
    public async Task ImportingAsksTheCode_AndTheFingerprintOfThePreview()
    {
        var (factory, admin, user, _, _) = await ArrangeAsync(postgres);
        await using var _ = factory;
        using var __ = admin;
        var file = await ExportAsync(admin, user, includeSecrets: false);

        (await admin.PostAsync("/api/v1/configuration/import", new { file = Convert.ToBase64String(file), passphrase = Passphrase, fingerprint = "x" }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ImportAsync(admin, user, file, fingerprint: null)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await AuditAsync(factory, AuditAction.ConfigurationImported)).Should().BeEmpty();
    }

    [Fact]
    public async Task AChangeAfterThePreview_MakesTheImportStale_AndNothingIsWritten()
    {
        var (factory, admin, user, _, _) = await ArrangeAsync(postgres);
        await using var _ = factory;
        using var __ = admin;
        var file = await ExportAsync(admin, user);
        var channels = await JsonOf(await admin.GetAsync("/api/v1/notifications/channels"));
        var ops = channels.EnumerateArray().Single(c => c.GetProperty("name").GetString() == "Ops").GetProperty("id").GetGuid();
        using (var renamed = await admin.SendAsync(HttpMethod.Put, $"/api/v1/notifications/channels/{ops}", new { type = "webhook", name = "Ops renamed", enabled = true }))
        {
            renamed.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        var preview = await JsonOf(await PreviewAsync(admin, file));
        Count(preview, "updated").Should().Be(1);

        using (var again = await admin.SendAsync(HttpMethod.Put, $"/api/v1/notifications/channels/{ops}", new { type = "webhook", name = "Ops renamed twice", enabled = true }))
        {
            again.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using var stale = await ImportAsync(admin, user, file, preview.GetProperty("fingerprint").GetString());
        stale.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await CodeOf(stale)).Should().Be("import_preview_stale");
        (await NamesAsync(admin, "/api/v1/notifications/channels")).Should().Contain("Ops renamed twice");
        (await AuditAsync(factory, AuditAction.ConfigurationImported)).Single().GetDetails()["reason"].Should().Be("import_preview_stale");
    }

    [Fact]
    public async Task AConflict_BlocksTheWholeImport()
    {
        var (factory, admin, user, sourceAgent, _) = await ArrangeAsync(postgres);
        await using var _ = factory;
        using var __ = admin;
        var file = await ExportAsync(admin, user);

        // The same tenant, its repository given another password since the export: a conflict, nothing applied.
        await using (var scope = TestTenants.Scope(factory))
        {
            var db = scope.ServiceProvider.GetRequiredService<BackupHubDbContext>();
            var other = scope.ServiceProvider.GetRequiredService<ITenantDataProtector>().Protect(RepositoryPasswords.Purpose, "another-repository-password");
            await db.Repositories.ExecuteUpdateAsync(s => s.SetProperty(r => r.EncryptedPassword, other), Ct);
        }

        using (var channel = await admin.PostAsync("/api/v1/agent-groups", new { name = "Removed later", color = "red" }))
        {
            channel.StatusCode.Should().Be(HttpStatusCode.Created);
        }

        var preview = await JsonOf(await PreviewAsync(admin, file, mode: "replace"));
        preview.GetProperty("canApply").GetBoolean().Should().BeFalse(preview.GetProperty("items").ToString());
        preview.GetProperty("items").EnumerateArray().Should().Contain(i => i.GetProperty("kind").GetString() == "repository" && i.GetProperty("action").GetString() == "Conflict");

        using var import = await ImportAsync(admin, user, file, preview.GetProperty("fingerprint").GetString(), mode: "replace");
        import.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await CodeOf(import)).Should().Be("import_conflicts");
        (await NamesAsync(admin, "/api/v1/agent-groups")).Should().Contain("Removed later", "nothing was deleted");
        sourceAgent.Should().NotBeEmpty();
    }

    [Fact]
    public async Task Anonymous_AndViewers_AreRefused()
    {
        var (factory, admin, user, _, _) = await ArrangeAsync(postgres);
        await using var _ = factory;
        using var __ = admin;
        var (viewer, viewerUser) = await SignedInAsync(factory, Roles.Viewer);
        using var ___ = viewer;
        using var anonymous = ApiClient.ForUrl(new Uri($"http://127.0.0.1:{factory.HttpPort}"));

        (await anonymous.PostAsync("/api/v1/configuration/export", new { passphrase = Passphrase })).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await viewer.PostAsync("/api/v1/configuration/export", new { passphrase = Passphrase, includeSecrets = true, code = Totp.Code(viewerUser.AuthenticatorKey!) }))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await viewer.PostAsync("/api/v1/configuration/import/preview", new { file = "AAAA", passphrase = Passphrase })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await AuditAsync(factory, AuditAction.ConfigurationExported)).Should().BeEmpty();
        user.Should().NotBeNull();
    }
}
