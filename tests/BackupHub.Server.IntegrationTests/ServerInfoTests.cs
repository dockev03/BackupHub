using System.Net;
using System.Net.Http.Json;
using BackupHub.Domain.Security;
using BackupHub.Server.IntegrationTests.Infrastructure;

namespace BackupHub.Server.IntegrationTests;

/// <summary><c>GET /api/v1/admin/server</c> and the <c>insecureHttp</c> flag of <c>GET /api/v1/auth/me</c> (first-run wizard, plain HTTP banner).</summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class ServerInfoTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Admin_SeesTheConfiguredPublicUrl()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres, new Dictionary<string, string?>
        {
            ["BackupHub:PublicUrl"] = "https://backup.example.test:8443",
        });
        var admin = await TestUsers.CreateAsync(factory);
        using var client = ApiClient.For(factory);
        await client.SignInAsync(admin);

        using var response = await client.GetAsync("/api/v1/admin/server");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<ServerInfoBody>(Ct);
        body!.PublicUrl.Should().Be("https://backup.example.test:8443/");
    }

    [Fact]
    public async Task PublicUrl_IsNull_WhenNotConfigured()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        var admin = await TestUsers.CreateAsync(factory);
        using var client = ApiClient.For(factory);
        await client.SignInAsync(admin);

        using var response = await client.GetAsync("/api/v1/admin/server");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadFromJsonAsync<ServerInfoBody>(Ct))!.PublicUrl.Should().BeNull();
    }

    [Fact]
    public async Task Viewer_AndAnonymous_AreRefused()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        var viewer = await TestUsers.CreateAsync(factory, Roles.Viewer);
        using var anonymous = ApiClient.For(factory);
        using (var response = await anonymous.GetAsync("/api/v1/admin/server"))
        {
            response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        using var client = ApiClient.For(factory);
        await client.SignInAsync(viewer);
        using var forbidden = await client.GetAsync("/api/v1/admin/server");
        forbidden.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Me_ReportsInsecureHttp_OnlyInPlainHttpMode()
    {
        await using var secure = await ServerFactory.CreateAsync(postgres);
        var user = await TestUsers.CreateAsync(secure);
        using var secureClient = ApiClient.For(secure);
        await secureClient.SignInAsync(user);
        using var secureMe = await secureClient.GetAsync("/api/v1/auth/me");
        (await secureMe.Content.ReadFromJsonAsync<MeBody>(Ct))!.InsecureHttp.Should().BeFalse();

        await using var plain = await ServerFactory.CreateAsync(postgres, new Dictionary<string, string?>
        {
            ["BackupHub:Ui:AllowInsecureHttp"] = "true",
        });
        plain.ClientOptions.BaseAddress = new Uri("http://localhost");
        var plainUser = await TestUsers.CreateAsync(plain);
        using var plainClient = ApiClient.For(plain);
        await plainClient.SignInAsync(plainUser);
        using var plainMe = await plainClient.GetAsync("/api/v1/auth/me");
        (await plainMe.Content.ReadFromJsonAsync<MeBody>(Ct))!.InsecureHttp.Should().BeTrue();
    }

    private sealed record ServerInfoBody(string? PublicUrl);

    private sealed record MeBody(bool InsecureHttp);
}
