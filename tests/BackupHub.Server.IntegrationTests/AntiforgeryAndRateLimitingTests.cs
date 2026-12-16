using System.Net;
using System.Net.Http.Json;
using BackupHub.Server.IntegrationTests.Infrastructure;

namespace BackupHub.Server.IntegrationTests;

/// <summary>S1: CSRF protection of every state-changing request, rate limiting of sign-in and setup.</summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class AntiforgeryAndRateLimitingTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task StateChangingRequest_WithoutToken_IsRefused()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        var user = await TestUsers.CreateAsync(factory);
        using var client = ApiClient.For(factory);
        await client.FetchXsrfTokenAsync();
        client.Xsrf.SendToken = false;

        using var login = await client.PostAsync("/api/v1/auth/login", new { userName = user.UserName, password = user.Password });

        login.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await login.Content.ReadAsStringAsync(Ct)).Should().Contain("anti-forgery");
    }

    [Fact]
    public async Task SignedInRequest_WithoutToken_IsRefused_EvenWithTheSessionCookie()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        var user = await TestUsers.CreateAsync(factory);
        using var client = ApiClient.For(factory);
        await client.SignInAsync(user);
        client.Xsrf.SendToken = false;

        using var regenerate = await client.PostAsync("/api/v1/auth/2fa/recovery-codes");

        regenerate.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    /// <summary>10c-3: every state-changing API endpoint, public ones included, refuses a request without the token.</summary>
    [Fact]
    public async Task EveryStateChangingEndpoint_WithoutToken_IsRefusedBeforeItsHandler()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        var admin = await TestUsers.CreateAsync(factory);
        using var client = ApiClient.For(factory);
        await client.SignInAsync(admin);
        client.Xsrf.SendToken = false;
        var checkedEndpoints = 0;

        foreach (var endpoint in AuthorizationPolicyTests.ApiEndpoints(factory).Where(e => !e.StartsWith("GET ", StringComparison.Ordinal)))
        {
            var separator = endpoint.IndexOf(' ', StringComparison.Ordinal);
            using var request = new HttpRequestMessage(new HttpMethod(endpoint[..separator]), new Uri(endpoint[(separator + 1)..], UriKind.Relative))
            {
                Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json"),
            };

            using var response = await client.Http.SendAsync(request, Ct);

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, endpoint);
            (await response.Content.ReadAsStringAsync(Ct)).Should().Contain("anti-forgery", endpoint);
            checkedEndpoints++;
        }

        checkedEndpoints.Should().BeGreaterThan(80);

        // The administrator's session is untouched: nothing above ran (no logout, no code counted towards a lockout).
        client.Xsrf.SendToken = true;
        using var me = await client.GetAsync("/api/v1/auth/me");
        me.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task TokenIssuedToAnotherIdentity_IsRefused()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        var user = await TestUsers.CreateAsync(factory);
        using var client = ApiClient.For(factory);
        await client.FetchXsrfTokenAsync();
        var anonymousToken = client.Xsrf.Token!;
        await client.SignInAsync(user);

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/v1/auth/2fa/recovery-codes", UriKind.Relative))
        {
            Content = JsonContent.Create(new { }),
        };
        client.Xsrf.SendToken = false;
        request.Headers.Add("X-XSRF-TOKEN", anonymousToken);
        using var response = await client.Http.SendAsync(request, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task TokenFromAnotherBrowser_IsRefused()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        var user = await TestUsers.CreateAsync(factory);
        using var attacker = ApiClient.For(factory);
        await attacker.FetchXsrfTokenAsync();
        using var victim = ApiClient.For(factory);
        await victim.FetchXsrfTokenAsync();
        victim.Xsrf.SendToken = false;

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/v1/auth/login", UriKind.Relative))
        {
            Content = JsonContent.Create(new { userName = user.UserName, password = user.Password }),
        };
        request.Headers.Add("X-XSRF-TOKEN", attacker.Xsrf.Token);
        using var response = await victim.Http.SendAsync(request, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, "the header token must match this browser's cookie token");
    }

    [Fact]
    public async Task SignIn_IsRateLimitedPerClient()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres, new Dictionary<string, string?>
        {
            ["BackupHub:Auth:RateLimitPermitLimit"] = "3",
            ["BackupHub:Auth:RateLimitWindow"] = "00:10:00",
            ["BackupHub:Auth:LockoutMaxFailedAttempts"] = "100",
        });
        var user = await TestUsers.CreateAsync(factory);
        using var client = ApiClient.For(factory);

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 4; i++)
        {
            using var login = await client.LoginAsync(user.UserName, "wrong password!");
            statuses.Add(login.StatusCode);
        }

        statuses.Should().Equal(HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.TooManyRequests);
        using var totp = await client.TotpAsync("123456");
        totp.StatusCode.Should().Be(HttpStatusCode.TooManyRequests, "all sign-in steps share the budget");
    }

    [Fact]
    public async Task Setup_IsRateLimited()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres, new Dictionary<string, string?>
        {
            ["BackupHub:Auth:RateLimitPermitLimit"] = "2",
            ["BackupHub:Auth:RateLimitWindow"] = "00:10:00",
        });
        using var client = ApiClient.For(factory);

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 3; i++)
        {
            using var check = await client.PostAsync("/api/v1/setup/token", new { token = "guess" });
            statuses.Add(check.StatusCode);
        }

        statuses.Should().Equal(HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.TooManyRequests);
    }
}
