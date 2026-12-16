using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BackupHub.Application.Destinations;
using BackupHub.Application.Tenants;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Destinations;
using BackupHub.Domain.Security;
using BackupHub.Infrastructure.Persistence;
using BackupHub.Server.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BackupHub.Server.IntegrationTests;

/// <summary>
/// Phase 04, sub-step 04a-1: destinations (CRUD, encrypted client and token, pasted token) with the authorisation
/// and the tenant isolation of S19.
/// </summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class DestinationTests(PostgresFixture postgres)
{
    private const string ClientId = "1234-abc.apps.googleusercontent.com";
    private const string ClientSecret = "GOCSPX-super-secret-value";

    private const string PastedToken = """
        Paste the following into your remote machine --->
        {"access_token":"ya29.pasted-access","token_type":"Bearer","refresh_token":"1//pasted-refresh","expiry":"2099-01-01T00:00:00.5Z"}
        <---End paste
        """;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<ApiClient> SignedInAsync(ServerFactory factory, string role = Roles.Admin, Guid? tenantId = null)
    {
        var user = await TestUsers.CreateAsync(factory, role, tenantId: tenantId);
        var client = ApiClient.For(factory);
        await client.SignInAsync(user);
        return client;
    }

    private static async Task<JsonElement> JsonOf(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    private static async Task<Guid> CreateAsync(ApiClient client, string name = "Drive perso", string? rootFolder = null)
    {
        using var response = await client.PostAsync("/api/v1/destinations", new { name, rootFolder, clientId = ClientId, clientSecret = ClientSecret });
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await JsonOf(response)).GetProperty("id").GetGuid();
    }

    private static async Task<List<AuditEntry>> AuditAsync(ServerFactory factory, AuditAction action)
    {
        await using var scope = TestTenants.Scope(factory);
        var db = scope.ServiceProvider.GetRequiredService<BackupHubDbContext>();
        return await db.AuditEntries.AsNoTracking().Where(e => e.Action == action).ToListAsync(Ct);
    }

    [Fact]
    public async Task Endpoints_RequireASignedInUser()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var anonymous = ApiClient.For(factory);
        var id = Guid.NewGuid();

        foreach (var path in new[] { "/api/v1/destinations", $"/api/v1/destinations/{id}", "/api/v1/destinations/oauth/availability" })
        {
            using var response = await anonymous.GetAsync(path);
            response.StatusCode.Should().Be(HttpStatusCode.Unauthorized, path);
        }

        using var create = await anonymous.PostAsync("/api/v1/destinations", new { name = "x", clientId = ClientId, clientSecret = ClientSecret });
        create.StatusCode.Should().BeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.BadRequest);
        using var start = await anonymous.PostAsync($"/api/v1/destinations/{id}/oauth/start");
        start.StatusCode.Should().BeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Viewer_MayRead_ButNotChange()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var admin = await SignedInAsync(factory);
        using var viewer = await SignedInAsync(factory, Roles.Viewer);
        var id = await CreateAsync(admin);

        using (var list = await viewer.GetAsync("/api/v1/destinations"))
        {
            list.StatusCode.Should().Be(HttpStatusCode.OK);
            (await JsonOf(list)).GetArrayLength().Should().Be(1);
        }

        using (var one = await viewer.GetAsync($"/api/v1/destinations/{id}"))
        {
            one.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using (var availability = await viewer.GetAsync("/api/v1/destinations/oauth/availability"))
        {
            availability.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        var path = $"/api/v1/destinations/{id}";
        (await viewer.PostAsync("/api/v1/destinations", new { name = "x", clientId = ClientId, clientSecret = ClientSecret })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await viewer.SendAsync(HttpMethod.Patch, path, new { name = "y" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await viewer.SendAsync(HttpMethod.Put, $"{path}/token", new { token = PastedToken })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await viewer.PostAsync($"{path}/oauth/start")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await viewer.PostAsync($"{path}/delete", new { code = viewer.Code() })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Create_StartsPending_AndNeverReturnsTheSecret()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var admin = await SignedInAsync(factory);

        using var response = await admin.PostAsync("/api/v1/destinations", new { name = "  Drive perso  ", rootFolder = "Sauvegardes/Serveurs", clientId = ClientId, clientSecret = ClientSecret });

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var text = await response.Content.ReadAsStringAsync(Ct);
        text.Should().NotContain(ClientSecret);
        var body = JsonDocument.Parse(text).RootElement;
        body.GetProperty("name").GetString().Should().Be("Drive perso");
        body.GetProperty("type").GetString().Should().Be("GoogleDrive");
        body.GetProperty("status").GetString().Should().Be("Pending");
        body.GetProperty("rootFolder").GetString().Should().Be("Sauvegardes/Serveurs");
        body.GetProperty("clientId").GetString().Should().Be(ClientId);
        body.GetProperty("scope").GetString().Should().Be("https://www.googleapis.com/auth/drive.file");
        body.GetProperty("hasToken").GetBoolean().Should().BeFalse();
        response.Headers.Location!.OriginalString.Should().EndWith(body.GetProperty("id").GetString());

        using var list = await admin.GetAsync("/api/v1/destinations");
        (await list.Content.ReadAsStringAsync(Ct)).Should().NotContain(ClientSecret);
    }

    [Fact]
    public async Task Create_DefaultsTheRootFolder()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var admin = await SignedInAsync(factory);

        using var response = await admin.PostAsync("/api/v1/destinations", new { name = "d", clientId = ClientId, clientSecret = ClientSecret });

        (await JsonOf(response)).GetProperty("rootFolder").GetString().Should().Be("BackupHub");
    }

    [Fact]
    public async Task TheClientAndTheToken_AreEncryptedAtRest_AndReadableOnlyByTheirTenant()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var admin = await SignedInAsync(factory);
        var id = await CreateAsync(admin);
        (await admin.SendAsync(HttpMethod.Put, $"/api/v1/destinations/{id}/token", new { token = PastedToken })).StatusCode.Should().Be(HttpStatusCode.OK);

        await using (var scope = TestTenants.Scope(factory))
        {
            var db = scope.ServiceProvider.GetRequiredService<BackupHubDbContext>();
            var stored = (await db.Destinations.AsNoTracking().SingleAsync(d => d.Id == id, Ct)).EncryptedRcloneConfig;
            stored.Should().NotContain(ClientSecret).And.NotContain(ClientId).And.NotContain("pasted-refresh");

            var protector = scope.ServiceProvider.GetRequiredService<ITenantDataProtector>();
            var json = protector.Unprotect("destination-config", stored);
            json.Should().Contain(ClientSecret).And.Contain("1//pasted-refresh");
        }

        var otherTenant = await TestTenants.CreateAsync(factory, "autre");
        await using var other = TestTenants.Scope(factory, otherTenant);
        string payload;
        await using (var own = TestTenants.Scope(factory))
        {
            payload = (await own.ServiceProvider.GetRequiredService<BackupHubDbContext>().Destinations.AsNoTracking().SingleAsync(Ct)).EncryptedRcloneConfig;
        }

        var foreign = () => other.ServiceProvider.GetRequiredService<ITenantDataProtector>().Unprotect("destination-config", payload);
        foreign.Should().Throw<System.Security.Cryptography.CryptographicException>();
    }

    [Theory]
    [InlineData("", "BackupHub", ClientId, ClientSecret, "name")]
    [InlineData("   ", "BackupHub", ClientId, ClientSecret, "name")]
    [InlineData("ok", "/absolute", ClientId, ClientSecret, "rootFolder")]
    [InlineData("ok", "a/../b", ClientId, ClientSecret, "rootFolder")]
    [InlineData("ok", "BackupHub", "", ClientSecret, "clientId")]
    [InlineData("ok", "BackupHub", "two words", ClientSecret, "clientId")]
    [InlineData("ok", "BackupHub", ClientId, "", "clientSecret")]
    public async Task Create_Invalid_IsRefused(string name, string rootFolder, string clientId, string clientSecret, string field)
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var admin = await SignedInAsync(factory);

        using var response = await admin.PostAsync("/api/v1/destinations", new { name, rootFolder, clientId, clientSecret });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await JsonOf(response)).GetProperty("errors").TryGetProperty(field, out _).Should().BeTrue();
        (await admin.GetAsync("/api/v1/destinations")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Names_AreUniquePerTenant_WithoutCase()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var admin = await SignedInAsync(factory);
        await CreateAsync(admin, "Drive");
        var second = await CreateAsync(admin, "Autre");

        using var duplicate = await admin.PostAsync("/api/v1/destinations", new { name = "DRIVE", clientId = ClientId, clientSecret = ClientSecret });
        using var rename = await admin.SendAsync(HttpMethod.Patch, $"/api/v1/destinations/{second}", new { name = "drive" });

        duplicate.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await JsonOf(duplicate)).GetProperty("code").GetString().Should().Be("name_taken");
        rename.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Update_ChangesTheNameAndTheFolder_AndKeepsTheSecrets()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var admin = await SignedInAsync(factory);
        var id = await CreateAsync(admin);

        using var response = await admin.SendAsync(HttpMethod.Patch, $"/api/v1/destinations/{id}", new { name = "Renommée", rootFolder = "Autre" });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await JsonOf(response);
        body.GetProperty("name").GetString().Should().Be("Renommée");
        body.GetProperty("rootFolder").GetString().Should().Be("Autre");
        body.GetProperty("clientId").GetString().Should().Be(ClientId);
        (await AuditAsync(factory, AuditAction.DestinationUpdated)).Should().ContainSingle();
    }

    [Fact]
    public async Task Update_Unknown_IsNotFound()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var admin = await SignedInAsync(factory);

        (await admin.SendAsync(HttpMethod.Patch, $"/api/v1/destinations/{Guid.NewGuid()}", new { name = "x" })).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Delete_RemovesTheDestination_AndIsAudited()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var admin = await SignedInAsync(factory);
        var id = await CreateAsync(admin);

        (await admin.PostAsync($"/api/v1/destinations/{id}/delete", new { code = admin.Code() })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await admin.GetAsync($"/api/v1/destinations/{id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await admin.PostAsync($"/api/v1/destinations/{id}/delete", new { code = admin.Code() })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await AuditAsync(factory, AuditAction.DestinationDeleted)).Should().ContainSingle();
    }

    [Fact]
    public async Task PastedToken_ConnectsTheDestination_WithoutEchoingIt()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var admin = await SignedInAsync(factory);
        var id = await CreateAsync(admin);

        using var response = await admin.SendAsync(HttpMethod.Put, $"/api/v1/destinations/{id}/token", new { token = PastedToken });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var text = await response.Content.ReadAsStringAsync(Ct);
        text.Should().NotContain("pasted-access").And.NotContain("pasted-refresh").And.NotContain(ClientSecret);
        var body = JsonDocument.Parse(text).RootElement;
        body.GetProperty("status").GetString().Should().Be("Connected");
        body.GetProperty("hasToken").GetBoolean().Should().BeTrue();
        body.GetProperty("tokenExpiresAt").GetDateTimeOffset().Year.Should().Be(2099);

        var audit = await AuditAsync(factory, AuditAction.DestinationAuthorized);
        audit.Should().ContainSingle();
        audit[0].GetDetails().Should().Contain("method", "paste");
        audit[0].Details.Should().NotContain("pasted");
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a token")]
    [InlineData("""{"access_token":"a"}""")]
    [InlineData("""{"access_token":"a","refresh_token":"r","token_type":"MAC"}""")]
    public async Task PastedToken_Invalid_IsRefused_AndLeavesTheDestinationPending(string token)
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var admin = await SignedInAsync(factory);
        var id = await CreateAsync(admin);

        using var response = await admin.SendAsync(HttpMethod.Put, $"/api/v1/destinations/{id}/token", new { token });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await JsonOf(response)).GetProperty("errors").TryGetProperty("token", out _).Should().BeTrue();
        (await JsonOf(await admin.GetAsync($"/api/v1/destinations/{id}"))).GetProperty("status").GetString().Should().Be("Pending");
    }

    [Fact]
    public async Task PastedToken_OnAnUnknownDestination_IsNotFound()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var admin = await SignedInAsync(factory);

        (await admin.SendAsync(HttpMethod.Put, $"/api/v1/destinations/{Guid.NewGuid()}/token", new { token = PastedToken })).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task AnotherTenant_NeitherSeesNorChangesTheDestination()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var admin = await SignedInAsync(factory);
        var id = await CreateAsync(admin);
        var otherTenant = await TestTenants.CreateAsync(factory, "autre");
        using var foreign = await SignedInAsync(factory, Roles.Admin, otherTenant);
        var path = $"/api/v1/destinations/{id}";

        using (var list = await foreign.GetAsync("/api/v1/destinations"))
        {
            (await JsonOf(list)).GetArrayLength().Should().Be(0);
        }

        (await foreign.GetAsync(path)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await foreign.SendAsync(HttpMethod.Patch, path, new { name = "pris" })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await foreign.SendAsync(HttpMethod.Put, $"{path}/token", new { token = PastedToken })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await foreign.PostAsync($"{path}/oauth/start")).StatusCode.Should().BeOneOf(HttpStatusCode.NotFound, HttpStatusCode.Conflict);
        (await foreign.PostAsync($"{path}/delete", new { code = foreign.Code() })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await JsonOf(await admin.GetAsync(path))).GetProperty("name").GetString().Should().Be("Drive perso");

        // The same name is free in another tenant.
        using var same = await foreign.PostAsync("/api/v1/destinations", new { name = "Drive perso", clientId = ClientId, clientSecret = ClientSecret });
        same.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task EveryChange_IsAudited_WithoutASecret()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var admin = await SignedInAsync(factory);
        await CreateAsync(admin);

        var created = await AuditAsync(factory, AuditAction.DestinationCreated);

        created.Should().ContainSingle();
        created[0].Target.Should().Be("Drive perso");
        created[0].Success.Should().BeTrue();
        created[0].Details.Should().NotContain(ClientSecret);
        created[0].GetDetails().Should().ContainKey("destinationId");
    }

    [Fact]
    public async Task ADestinationWhoseKeysWereLost_StaysListedAndDeletable()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var admin = await SignedInAsync(factory);
        var id = await CreateAsync(admin);
        await using (var scope = TestTenants.Scope(factory))
        {
            var db = scope.ServiceProvider.GetRequiredService<BackupHubDbContext>();
            await db.Database.ExecuteSqlRawAsync("UPDATE \"Destinations\" SET \"EncryptedRcloneConfig\" = 'not-protected-data'", Ct);
        }

        using var response = await admin.GetAsync($"/api/v1/destinations/{id}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await JsonOf(response)).GetProperty("clientId").GetString().Should().BeEmpty();
        (await admin.PostAsync($"/api/v1/destinations/{id}/delete", new { code = admin.Code() })).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }
}
