using System.Net;
using System.Net.Http.Json;
using BackupHub.Application.Tenants;
using BackupHub.Domain.Security;
using BackupHub.Domain.Tenants;
using BackupHub.Infrastructure.Identity;
using BackupHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing.Handlers;
using Microsoft.Extensions.DependencyInjection;

namespace BackupHub.Server.IntegrationTests.Infrastructure;

/// <summary>An account created directly in the database, with its second factor if enrolled.</summary>
public sealed record TestUser(Guid Id, string UserName, string Password, string? AuthenticatorKey, IReadOnlyList<string> RecoveryCodes);

/// <summary>
/// Plays the front's part in the anti-forgery protocol: remembers the <c>XSRF-TOKEN</c> cookie value from responses
/// and echoes it in <c>X-XSRF-TOKEN</c> on state-changing requests.
/// </summary>
public sealed class XsrfHandler : DelegatingHandler
{
    public string? Token { get; private set; }

    /// <summary>Turned off to test the refusal.</summary>
    public bool SendToken { get; set; } = true;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (SendToken && Token is not null && request.Method != HttpMethod.Get && request.Method != HttpMethod.Head)
        {
            request.Headers.Remove("X-XSRF-TOKEN");
            request.Headers.Add("X-XSRF-TOKEN", Token);
        }

        var response = await base.SendAsync(request, cancellationToken);
        if (response.Headers.TryGetValues("Set-Cookie", out var cookies))
        {
            foreach (var cookie in cookies)
            {
                if (cookie.StartsWith("XSRF-TOKEN=", StringComparison.Ordinal))
                {
                    Token = Uri.UnescapeDataString(cookie["XSRF-TOKEN=".Length..].Split(';')[0]);
                }
            }
        }

        return response;
    }
}

/// <summary>A browser-like client: cookies, anti-forgery token, helpers for the sign-in steps.</summary>
public sealed class ApiClient : IDisposable
{
    private ApiClient(HttpClient http, XsrfHandler xsrf)
    {
        Http = http;
        Xsrf = xsrf;
    }

    public HttpClient Http { get; }

    public XsrfHandler Xsrf { get; }

    /// <summary>Client of the in-memory test server.</summary>
    public static ApiClient For(ServerFactory factory, Uri? baseAddress = null)
    {
        var xsrf = new XsrfHandler();
        var http = factory.CreateDefaultClient(baseAddress ?? factory.ClientOptions.BaseAddress, xsrf, new CookieContainerHandler());
        return new ApiClient(http, xsrf);
    }

    /// <summary>Client of a real Kestrel listener.</summary>
    public static ApiClient ForUrl(Uri baseAddress)
    {
        var xsrf = new XsrfHandler { InnerHandler = new HttpClientHandler { CookieContainer = new CookieContainer(), AllowAutoRedirect = false } };
        return new ApiClient(new HttpClient(xsrf) { BaseAddress = baseAddress }, xsrf);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async Task FetchXsrfTokenAsync()
    {
        using var response = await Http.GetAsync(new Uri("/api/v1/auth/antiforgery", UriKind.Relative), Ct);
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    public async Task<HttpResponseMessage> PostAsync(string path, object? body = null)
    {
        if (Xsrf.Token is null)
        {
            await FetchXsrfTokenAsync();
        }

        return await Http.PostAsJsonAsync(new Uri(path, UriKind.Relative), body ?? new { }, Ct);
    }

    /// <summary>Any method with the anti-forgery token, as the SPA sends it (PATCH, PUT, DELETE).</summary>
    public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body = null)
    {
        if (Xsrf.Token is null)
        {
            await FetchXsrfTokenAsync();
        }

        using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        return await Http.SendAsync(request, Ct);
    }

    public Task<HttpResponseMessage> GetAsync(string path) => Http.GetAsync(new Uri(path, UriKind.Relative), Ct);

    public Task<HttpResponseMessage> LoginAsync(string userName, string password) =>
        PostAsync("/api/v1/auth/login", new { userName, password });

    public Task<HttpResponseMessage> TotpAsync(string code) => PostAsync("/api/v1/auth/login/2fa", new { code });

    public Task<HttpResponseMessage> RecoveryAsync(string code) => PostAsync("/api/v1/auth/login/recovery", new { code });

    /// <summary>The account signed in by <see cref="SignInAsync"/>, if any.</summary>
    public TestUser? User { get; private set; }

    /// <summary>The current TOTP code of the signed-in account, for the actions that ask it again (10c-2).</summary>
    public string Code() => Totp.Code(User?.AuthenticatorKey ?? throw new InvalidOperationException("No enrolled account is signed in."));

    /// <summary>Password + TOTP; fails the test if any step is refused.</summary>
    public async Task SignInAsync(TestUser user)
    {
        User = user;
        using (var login = await LoginAsync(user.UserName, user.Password))
        {
            login.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        if (user.AuthenticatorKey is not null)
        {
            using var totp = await TotpAsync(Totp.Code(user.AuthenticatorKey));
            totp.StatusCode.Should().Be(HttpStatusCode.OK);
        }
    }

    public void Dispose() => Http.Dispose();
}

public static class TestTenants
{
    /// <summary>A service scope working for a tenant (the default one unless given), like a request or a job would.</summary>
    public static AsyncServiceScope Scope(ServerFactory factory, Guid? tenantId = null)
    {
        var scope = factory.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ITenantScope>().Enter(tenantId ?? Tenant.DefaultId);
        return scope;
    }

    /// <summary>Adds a second tenant, as a future tenant-management feature would.</summary>
    public static async Task<Guid> CreateAsync(ServerFactory factory, string name)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BackupHubDbContext>();
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Name = name, CreatedAt = DateTimeOffset.UtcNow };
        db.Tenants.Add(tenant);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return tenant.Id;
    }
}

public static class TestUsers
{
    public const string DefaultPassword = "correct horse battery staple";

    /// <summary>Creates an account; <paramref name="enrolled"/> gives it an authenticator key and recovery codes.</summary>
    public static async Task<TestUser> CreateAsync(ServerFactory factory, string role = Roles.Admin, bool enrolled = true, string? userName = null, Guid? tenantId = null)
    {
        await using var scope = TestTenants.Scope(factory, tenantId);
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = new ApplicationUser { UserName = userName ?? $"user-{Guid.NewGuid():N}", CreatedAt = DateTimeOffset.UtcNow };
        (await userManager.CreateAsync(user, DefaultPassword)).Succeeded.Should().BeTrue();
        (await userManager.AddToRoleAsync(user, role)).Succeeded.Should().BeTrue();
        if (!enrolled)
        {
            return new TestUser(user.Id, user.UserName, DefaultPassword, null, []);
        }

        await userManager.ResetAuthenticatorKeyAsync(user);
        var key = await userManager.GetAuthenticatorKeyAsync(user);
        await userManager.SetTwoFactorEnabledAsync(user, true);
        var codes = await userManager.GenerateNewTwoFactorRecoveryCodesAsync(user, 10);
        return new TestUser(user.Id, user.UserName, DefaultPassword, key, codes!.ToList());
    }
}
