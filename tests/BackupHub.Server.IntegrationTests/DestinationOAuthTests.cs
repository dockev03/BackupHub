using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Web;
using BackupHub.Application.Destinations;
using BackupHub.Application.Tenants;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Destinations;
using BackupHub.Infrastructure.Destinations;
using BackupHub.Infrastructure.Persistence;
using BackupHub.Server.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BackupHub.Server.IntegrationTests;

/// <summary>
/// Phase 04, sub-step 04a-1: the integrated Google OAuth flow with a fake Google, and the anonymous callback
/// authenticated by its signed <c>state</c> alone (ADR-0016).
/// </summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class DestinationOAuthTests(PostgresFixture postgres)
{
    private const string PublicUrl = "https://backup.example.test";
    private const string ClientId = "1234-abc.apps.googleusercontent.com";
    private const string ClientSecret = "GOCSPX-super-secret-value";
    private const string AuthorizationCode = "4/0AX4XfWh-one-time-code";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<ServerFactory> CreateFactoryAsync(PostgresFixture postgres, FakeGoogle google, string? publicUrl = PublicUrl, IDictionary<string, string?>? extra = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["BackupHub:PublicUrl"] = publicUrl,
            ["BackupHub:Destinations:Google:AuthorizationEndpoint"] = google.AuthorizationEndpoint,
            ["BackupHub:Destinations:Google:TokenEndpoint"] = google.TokenEndpoint,
        };
        foreach (var (key, value) in extra ?? new Dictionary<string, string?>())
        {
            settings[key] = value;
        }

        return ServerFactory.CreateAsync(postgres, settings);
    }

    private static async Task<ApiClient> SignedInAsync(ServerFactory factory, Guid? tenantId = null)
    {
        var user = await TestUsers.CreateAsync(factory, tenantId: tenantId);
        var client = ApiClient.For(factory);
        await client.SignInAsync(user);
        return client;
    }

    private static async Task<JsonElement> JsonOf(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    private static async Task<Guid> CreateDestinationAsync(ApiClient client, string name = "Drive perso")
    {
        using var response = await client.PostAsync("/api/v1/destinations", new { name, clientId = ClientId, clientSecret = ClientSecret });
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await JsonOf(response)).GetProperty("id").GetGuid();
    }

    /// <summary>Starts the flow and returns the parameters Google would receive.</summary>
    private static async Task<(string State, Uri Url)> StartAsync(ApiClient client, Guid id)
    {
        using var response = await client.PostAsync($"/api/v1/destinations/{id}/oauth/start");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        var url = new Uri((await JsonOf(response)).GetProperty("authorizationUrl").GetString()!);
        return (HttpUtility.ParseQueryString(url.Query)["state"]!, url);
    }

    private static string CallbackPath(string? state, string? code = AuthorizationCode, string? error = null)
    {
        var query = HttpUtility.ParseQueryString(string.Empty);
        if (state is not null)
        {
            query["state"] = state;
        }

        if (code is not null)
        {
            query["code"] = code;
        }

        if (error is not null)
        {
            query["error"] = error;
        }

        return $"/api/v1/destinations/oauth/callback?{query}";
    }

    private static async Task<(HttpStatusCode Status, string Location)> CallbackAsync(ServerFactory factory, string path)
    {
        // A browser coming back from Google: no session cookie (SameSite=Strict), so a fresh anonymous client.
        using var anonymous = ApiClient.For(factory);
        using var response = await anonymous.GetAsync(path);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        return (response.StatusCode, response.Headers.Location?.OriginalString ?? string.Empty);
    }

    private static async Task<DestinationDto> ReadAsync(ServerFactory factory, Guid id, Guid? tenantId = null)
    {
        await using var scope = TestTenants.Scope(factory, tenantId);
        return (await scope.ServiceProvider.GetRequiredService<IDestinations>().GetAsync(id, Ct))!;
    }

    private static async Task<DestinationConfig> ReadConfigAsync(ServerFactory factory, Guid id)
    {
        await using var scope = TestTenants.Scope(factory);
        var stored = (await scope.ServiceProvider.GetRequiredService<BackupHubDbContext>().Destinations.AsNoTracking().SingleAsync(d => d.Id == id, Ct)).EncryptedRcloneConfig;
        return System.Text.Json.JsonSerializer.Deserialize<DestinationConfig>(scope.ServiceProvider.GetRequiredService<ITenantDataProtector>().Unprotect("destination-config", stored))!;
    }

    private static async Task<List<AuditEntry>> AuditAsync(ServerFactory factory, AuditAction action)
    {
        await using var scope = TestTenants.Scope(factory);
        return await scope.ServiceProvider.GetRequiredService<BackupHubDbContext>().AuditEntries.AsNoTracking().Where(e => e.Action == action).ToListAsync(Ct);
    }

    [Theory]
    [InlineData(null, false, "public_url_missing")]
    [InlineData("http://backup.example.test", false, "not_https")]
    [InlineData("http://192.168.1.10:8080", false, "not_https")]
    [InlineData("https://192.168.1.10:8443", false, "host_is_ip")]
    [InlineData("https://[2001:db8::1]:8443", false, "host_is_ip")]
    [InlineData("https://backup.example.test", true, null)]
    [InlineData("https://backup.example.test:8443/", true, null)]
    [InlineData("http://localhost:8080", true, null)]
    public void Availability_DependsOnThePublicUrl(string? publicUrl, bool available, string? reason)
    {
        var result = Server.Destinations.OAuthRedirect.Evaluate(publicUrl is null ? null : new Uri(publicUrl), "scope");

        result.Available.Should().Be(available);
        result.Reason.Should().Be(reason);
        (result.RedirectUri is not null).Should().Be(available);
    }

    [Fact]
    public void Availability_TheRedirectUri_KeepsThePathPrefixOfAProxy()
    {
        var result = Server.Destinations.OAuthRedirect.Evaluate(new Uri("https://example.test/backup/"), "scope");

        result.RedirectUri!.AbsoluteUri.Should().Be("https://example.test/backup/api/v1/destinations/oauth/callback");
    }

    [Fact]
    public async Task Availability_Endpoint_TellsTheRedirectUriToRegister()
    {
        await using var google = await FakeGoogle.StartAsync();
        await using var factory = await CreateFactoryAsync(postgres, google);
        using var admin = await SignedInAsync(factory);

        using var response = await admin.GetAsync("/api/v1/destinations/oauth/availability");

        var body = await JsonOf(response);
        body.GetProperty("available").GetBoolean().Should().BeTrue();
        body.GetProperty("redirectUri").GetString().Should().Be("https://backup.example.test/api/v1/destinations/oauth/callback");
        body.GetProperty("scope").GetString().Should().Be("https://www.googleapis.com/auth/drive.file");
    }

    [Fact]
    public async Task Start_WithoutAUsablePublicUrl_IsRefused_ToPasteTheTokenInstead()
    {
        await using var google = await FakeGoogle.StartAsync();
        await using var factory = await CreateFactoryAsync(postgres, google, publicUrl: null);
        using var admin = await SignedInAsync(factory);
        var id = await CreateDestinationAsync(admin);

        using var response = await admin.PostAsync($"/api/v1/destinations/{id}/oauth/start");

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var body = await JsonOf(response);
        body.GetProperty("code").GetString().Should().Be("oauth_unavailable");
        body.GetProperty("reason").GetString().Should().Be("public_url_missing");
    }

    [Fact]
    public async Task Start_OfAnUnknownDestination_IsNotFound()
    {
        await using var google = await FakeGoogle.StartAsync();
        await using var factory = await CreateFactoryAsync(postgres, google);
        using var admin = await SignedInAsync(factory);

        (await admin.PostAsync($"/api/v1/destinations/{Guid.NewGuid()}/oauth/start")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task TheFullFlow_StoresTheTokenInTheFormatRclone_AndConnectsTheDestination()
    {
        await using var google = await FakeGoogle.StartAsync();
        await using var factory = await CreateFactoryAsync(postgres, google);
        using var admin = await SignedInAsync(factory);
        var id = await CreateDestinationAsync(admin);

        var (state, url) = await StartAsync(admin, id);
        var query = HttpUtility.ParseQueryString(url.Query);
        url.GetLeftPart(UriPartial.Path).Should().Be(google.AuthorizationEndpoint);
        query["client_id"].Should().Be(ClientId);
        query["redirect_uri"].Should().Be("https://backup.example.test/api/v1/destinations/oauth/callback");
        query["response_type"].Should().Be("code");
        query["scope"].Should().Be("https://www.googleapis.com/auth/drive.file");
        query["access_type"].Should().Be("offline");
        query["prompt"].Should().Be("consent");
        url.Query.Should().NotContain(ClientSecret);

        var (status, location) = await CallbackAsync(factory, CallbackPath(state));

        status.Should().Be(HttpStatusCode.Redirect);
        location.Should().Be($"/destinations?oauth=ok&id={id}");
        var exchange = google.Requests.Should().ContainSingle().Subject;
        exchange["code"].Should().Be(AuthorizationCode);
        exchange["client_id"].Should().Be(ClientId);
        exchange["client_secret"].Should().Be(ClientSecret);
        exchange["redirect_uri"].Should().Be("https://backup.example.test/api/v1/destinations/oauth/callback");
        exchange["grant_type"].Should().Be("authorization_code");

        var destination = await ReadAsync(factory, id);
        destination.Status.Should().Be(DestinationStatus.Connected);
        destination.HasToken.Should().BeTrue();
        destination.TokenExpiresAt.Should().BeAfter(DateTimeOffset.UtcNow.AddMinutes(30));
        var config = await ReadConfigAsync(factory, id);
        using var token = JsonDocument.Parse(config.TokenJson!);
        token.RootElement.GetProperty("access_token").GetString().Should().Be("fake-access");
        token.RootElement.GetProperty("refresh_token").GetString().Should().Be("fake-refresh");
        token.RootElement.GetProperty("token_type").GetString().Should().Be("Bearer");
        DateTimeOffset.Parse(token.RootElement.GetProperty("expiry").GetString()!, System.Globalization.CultureInfo.InvariantCulture).Should().BeAfter(DateTimeOffset.UtcNow);

        var audit = await AuditAsync(factory, AuditAction.DestinationAuthorized);
        audit.Should().ContainSingle();
        audit[0].GetDetails().Should().Contain("method", "oauth");
        audit[0].Details.Should().NotContain("fake-").And.NotContain(ClientSecret);
    }

    [Fact]
    public async Task AStateThatIsNotOurs_IsRefused_WithoutTouchingAnything()
    {
        await using var google = await FakeGoogle.StartAsync();
        await using var factory = await CreateFactoryAsync(postgres, google);
        using var admin = await SignedInAsync(factory);
        var id = await CreateDestinationAsync(admin);
        var (state, _) = await StartAsync(admin, id);
        var altered = state[..^2] + (state[^2] == 'A' ? "B" : "A") + state[^1];

        foreach (var forged in new string?[] { null, string.Empty, "garbage", Convert.ToBase64String(Guid.NewGuid().ToByteArray()), altered, new string('a', 5000) })
        {
            var (status, location) = await CallbackAsync(factory, CallbackPath(forged));
            status.Should().Be(HttpStatusCode.Redirect);
            location.Should().Be("/destinations?oauth=state_invalid");
        }

        google.Requests.Should().BeEmpty();
        (await ReadAsync(factory, id)).Status.Should().Be(DestinationStatus.Pending);
        (await AuditAsync(factory, AuditAction.DestinationAuthorizationFailed)).Should().HaveCount(6);
    }

    [Fact]
    public async Task AReplayedState_IsRefused_AndKeepsTheFirstToken()
    {
        await using var google = await FakeGoogle.StartAsync();
        await using var factory = await CreateFactoryAsync(postgres, google);
        using var admin = await SignedInAsync(factory);
        var id = await CreateDestinationAsync(admin);
        var (state, _) = await StartAsync(admin, id);
        (await CallbackAsync(factory, CallbackPath(state))).Location.Should().Contain("oauth=ok");
        google.Answer = () => (200, FakeGoogle.Token(refreshToken: "second-refresh"), TimeSpan.Zero, null);

        var replay = await CallbackAsync(factory, CallbackPath(state));

        replay.Location.Should().Be($"/destinations?oauth=state_invalid");
        google.Requests.Should().ContainSingle();
        (await ReadConfigAsync(factory, id)).TokenJson.Should().Contain("fake-refresh");
    }

    [Fact]
    public async Task AnExpiredState_IsRefused()
    {
        await using var google = await FakeGoogle.StartAsync();
        await using var factory = await CreateFactoryAsync(postgres, google);
        using var admin = await SignedInAsync(factory);
        var id = await CreateDestinationAsync(admin);
        var (state, _) = await StartAsync(admin, id);
        var protector = factory.Services.GetRequiredService<OAuthStateProtector>();
        var valid = protector.Unprotect(state)!;
        var expired = protector.Protect(valid with { ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1) });

        var result = await CallbackAsync(factory, CallbackPath(expired));

        result.Location.Should().Be("/destinations?oauth=state_invalid");
        google.Requests.Should().BeEmpty();
        (await ReadAsync(factory, id)).Status.Should().Be(DestinationStatus.Pending);
    }

    [Fact]
    public async Task AStateStartedAgain_ReplacesTheFirstOne()
    {
        await using var google = await FakeGoogle.StartAsync();
        await using var factory = await CreateFactoryAsync(postgres, google);
        using var admin = await SignedInAsync(factory);
        var id = await CreateDestinationAsync(admin);
        var (first, _) = await StartAsync(admin, id);
        var (second, _) = await StartAsync(admin, id);

        (await CallbackAsync(factory, CallbackPath(first))).Location.Should().Be("/destinations?oauth=state_invalid");
        // A refused attempt burns the pending authorisation: the administrator starts again.
        (await CallbackAsync(factory, CallbackPath(second))).Location.Should().Be("/destinations?oauth=state_invalid");

        var (third, _) = await StartAsync(admin, id);
        (await CallbackAsync(factory, CallbackPath(third))).Location.Should().StartWith("/destinations?oauth=ok");
    }

    [Fact]
    public async Task AStateForADestinationOfAnotherTenant_IsRefused()
    {
        await using var google = await FakeGoogle.StartAsync();
        await using var factory = await CreateFactoryAsync(postgres, google);
        using var admin = await SignedInAsync(factory);
        var otherTenant = await TestTenants.CreateAsync(factory, "autre");
        using var foreign = await SignedInAsync(factory, otherTenant);
        var foreignId = await CreateDestinationAsync(foreign, "Drive de l'autre");
        var (foreignState, _) = await StartAsync(foreign, foreignId);
        var protector = factory.Services.GetRequiredService<OAuthStateProtector>();
        // A state signed for the first tenant, naming the destination of the other one.
        var crossed = protector.Unprotect(foreignState)! with { TenantId = Domain.Tenants.Tenant.DefaultId };

        var result = await CallbackAsync(factory, CallbackPath(protector.Protect(crossed)));

        result.Location.Should().Be("/destinations?oauth=state_invalid");
        google.Requests.Should().BeEmpty();
        (await ReadAsync(factory, foreignId, otherTenant)).Status.Should().Be(DestinationStatus.Pending);
    }

    [Fact]
    public async Task WhenTheAdministratorRefuses_NothingIsStored_AndTheStateIsBurnt()
    {
        await using var google = await FakeGoogle.StartAsync();
        await using var factory = await CreateFactoryAsync(postgres, google);
        using var admin = await SignedInAsync(factory);
        var id = await CreateDestinationAsync(admin);
        var (state, _) = await StartAsync(admin, id);

        var denied = await CallbackAsync(factory, CallbackPath(state, code: null, error: "access_denied"));
        var again = await CallbackAsync(factory, CallbackPath(state));

        denied.Location.Should().Be($"/destinations?oauth=denied&id={id}");
        again.Location.Should().Be("/destinations?oauth=state_invalid");
        google.Requests.Should().BeEmpty();
        (await ReadAsync(factory, id)).Status.Should().Be(DestinationStatus.Pending);
        var failures = await AuditAsync(factory, AuditAction.DestinationAuthorizationFailed);
        failures.Select(f => f.GetDetails()["reason"]).Should().Contain(["denied", "state_invalid"]);
    }

    [Fact]
    public async Task AMissingCode_IsAFailedExchange()
    {
        await using var google = await FakeGoogle.StartAsync();
        await using var factory = await CreateFactoryAsync(postgres, google);
        using var admin = await SignedInAsync(factory);
        var id = await CreateDestinationAsync(admin);
        var (state, _) = await StartAsync(admin, id);

        var result = await CallbackAsync(factory, CallbackPath(state, code: null));

        result.Location.Should().Be($"/destinations?oauth=exchange_failed&id={id}");
        google.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task WhenGoogleRefusesTheCode_TheDestinationStaysPending_AndNothingLeaks()
    {
        await using var google = await FakeGoogle.StartAsync();
        google.Answer = () => (400, """{"error":"invalid_grant","error_description":"Bad Request"}""", TimeSpan.Zero, null);
        await using var factory = await CreateFactoryAsync(postgres, google);
        using var admin = await SignedInAsync(factory);
        var id = await CreateDestinationAsync(admin);
        var (state, _) = await StartAsync(admin, id);

        var result = await CallbackAsync(factory, CallbackPath(state));

        result.Location.Should().Be($"/destinations?oauth=exchange_failed&id={id}");
        (await ReadAsync(factory, id)).Status.Should().Be(DestinationStatus.Pending);
        var failures = await AuditAsync(factory, AuditAction.DestinationAuthorizationFailed);
        failures.Should().ContainSingle();
        failures[0].GetDetails()["reason"].Should().Be("exchange_failed");
        NothingSecretIn(factory, failures);
    }

    [Fact]
    public async Task WithoutARefreshToken_TheDestinationStaysPending()
    {
        await using var google = await FakeGoogle.StartAsync();
        google.Answer = () => (200, FakeGoogle.Token(refreshToken: null), TimeSpan.Zero, null);
        await using var factory = await CreateFactoryAsync(postgres, google);
        using var admin = await SignedInAsync(factory);
        var id = await CreateDestinationAsync(admin);
        var (state, _) = await StartAsync(admin, id);

        var result = await CallbackAsync(factory, CallbackPath(state));

        result.Location.Should().Be($"/destinations?oauth=no_refresh_token&id={id}");
        (await ReadAsync(factory, id)).HasToken.Should().BeFalse();
    }

    [Fact]
    public async Task ASlowGoogle_TimesOutTheExchange()
    {
        await using var google = await FakeGoogle.StartAsync();
        google.Answer = () => (200, FakeGoogle.Token(), TimeSpan.FromSeconds(10), null);
        await using var factory = await CreateFactoryAsync(postgres, google, extra: new Dictionary<string, string?> { ["BackupHub:Destinations:Google:TokenRequestTimeout"] = "00:00:01" });
        using var admin = await SignedInAsync(factory);
        var id = await CreateDestinationAsync(admin);
        var (state, _) = await StartAsync(admin, id);

        var result = await CallbackAsync(factory, CallbackPath(state));

        result.Location.Should().Be($"/destinations?oauth=exchange_failed&id={id}");
        (await ReadAsync(factory, id)).Status.Should().Be(DestinationStatus.Pending);
    }

    [Fact]
    public async Task AnOversizedOrRedirectedAnswer_IsAFailedExchange()
    {
        await using var google = await FakeGoogle.StartAsync();
        await using var factory = await CreateFactoryAsync(postgres, google);
        using var admin = await SignedInAsync(factory);
        var id = await CreateDestinationAsync(admin);

        google.Answer = () => (200, FakeGoogle.Token(accessToken: new string('x', 200_000)), TimeSpan.Zero, null);
        var (huge, _) = await StartAsync(admin, id);
        (await CallbackAsync(factory, CallbackPath(huge))).Location.Should().Contain("oauth=exchange_failed");

        google.Answer = () => (302, string.Empty, TimeSpan.Zero, "http://127.0.0.1:1/elsewhere");
        var (redirected, _) = await StartAsync(admin, id);
        (await CallbackAsync(factory, CallbackPath(redirected))).Location.Should().Contain("oauth=exchange_failed");

        (await ReadAsync(factory, id)).Status.Should().Be(DestinationStatus.Pending);
    }

    [Fact]
    public async Task TheCallback_IsRateLimited()
    {
        await using var google = await FakeGoogle.StartAsync();
        await using var factory = await CreateFactoryAsync(postgres, google, extra: new Dictionary<string, string?> { ["BackupHub:Auth:RateLimitPermitLimit"] = "3" });
        using var anonymous = ApiClient.For(factory);

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 5; i++)
        {
            using var response = await anonymous.GetAsync(CallbackPath("garbage"));
            statuses.Add(response.StatusCode);
        }

        statuses.Should().Contain(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task Callback_WithoutAUsablePublicUrl_IsRefused()
    {
        await using var google = await FakeGoogle.StartAsync();
        await using var factory = await CreateFactoryAsync(postgres, google, publicUrl: null);

        var result = await CallbackAsync(factory, CallbackPath("anything"));

        result.Location.Should().Be("/destinations?oauth=state_invalid");
    }

    [Fact]
    public async Task TheServerLogs_NeverHoldASecret()
    {
        await using var google = await FakeGoogle.StartAsync();
        google.Answer = () => (500, "boom", TimeSpan.Zero, null);
        await using var factory = await CreateFactoryAsync(postgres, google);
        using var admin = await SignedInAsync(factory);
        var id = await CreateDestinationAsync(admin);
        var (state, _) = await StartAsync(admin, id);
        await CallbackAsync(factory, CallbackPath(state));

        factory.Logs.AllMessages.Should().Contain(m => m.Contains("HTTP 500", StringComparison.Ordinal));
        factory.Logs.AllMessages.Should().NotContain(m =>
            m.Contains(ClientSecret, StringComparison.Ordinal)
            || m.Contains(AuthorizationCode, StringComparison.Ordinal)
            || m.Contains(state, StringComparison.Ordinal));
    }

    [Fact]
    public void Options_MustUseHttps_ExceptOnLoopback()
    {
        var validator = new GoogleOAuthOptionsValidator();

        validator.Validate(null, new GoogleOAuthOptions()).Succeeded.Should().BeTrue();
        validator.Validate(null, new GoogleOAuthOptions { TokenEndpoint = "http://127.0.0.1:5000/token" }).Succeeded.Should().BeTrue();
        validator.Validate(null, new GoogleOAuthOptions { TokenEndpoint = "http://oauth.example.test/token" }).Failed.Should().BeTrue();
        validator.Validate(null, new GoogleOAuthOptions { AuthorizationEndpoint = "ftp://example.test/auth" }).Failed.Should().BeTrue();
        validator.Validate(null, new GoogleOAuthOptions { AuthorizationEndpoint = "https://user:pass@example.test/auth" }).Failed.Should().BeTrue();
        validator.Validate(null, new GoogleOAuthOptions { TokenEndpoint = "https://example.test/token?x=1" }).Failed.Should().BeTrue();
        validator.Validate(null, new GoogleOAuthOptions { Scope = "a b" }).Failed.Should().BeTrue();
    }

    private static void NothingSecretIn(ServerFactory factory, IEnumerable<AuditEntry> entries)
    {
        foreach (var entry in entries)
        {
            entry.Details.Should().NotContain(ClientSecret).And.NotContain(AuthorizationCode);
        }

        factory.Logs.AllMessages.Should().NotContain(m => m.Contains(ClientSecret, StringComparison.Ordinal) || m.Contains(AuthorizationCode, StringComparison.Ordinal));
    }
}
