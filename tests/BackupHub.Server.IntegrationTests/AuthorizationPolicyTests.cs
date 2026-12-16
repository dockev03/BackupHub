using System.Net;
using BackupHub.Domain.Security;
using BackupHub.Server.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace BackupHub.Server.IntegrationTests;

/// <summary>
/// S1 and the security review checklist, over <b>every</b> API endpoint (new endpoints are covered automatically):
/// anonymous and password-only sessions reach nothing outside the sign-in and enrolment endpoints, and Viewer
/// changes nothing.
/// </summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class AuthorizationPolicyTests(PostgresFixture postgres)
{
    /// <summary>Reachable without any session, by design.</summary>
    private static readonly HashSet<string> Public = new(StringComparer.Ordinal)
    {
        "GET /api/v1/auth/antiforgery",
        "POST /api/v1/auth/login",
        "POST /api/v1/auth/login/2fa",
        "POST /api/v1/auth/login/recovery",
        // Second step by passkey (10c-1): needs the pending password step, like /login/2fa (PasskeyTests).
        "POST /api/v1/auth/login/passkey/options",
        "POST /api/v1/auth/login/passkey",
        "POST /api/v1/auth/logout",
        // The sign-in page needs the brand; it holds nothing private (BrandingTests).
        "GET /api/v1/branding",
        // Setup endpoints answer 404 as soon as an account exists (SetupAndEnrollmentTests).
        "GET /api/v1/setup/status",
        "POST /api/v1/setup/token",
        "POST /api/v1/setup/admin",
        // Google redirects the browser here without the SameSite=Strict session cookie: the signed, one-use, expiring
        // state is the credential, and the route is rate limited (ADR-0016, DestinationOAuthTests).
        "GET /api/v1/destinations/oauth/callback",
        // Activation links (10c-2): the one-use, expiring token is the credential; rate limited (UserManagementTests).
        "POST /api/v1/activation/check",
        "POST /api/v1/activation",
    };

    /// <summary>The only endpoints a password-only session reaches (second factor not enrolled yet).</summary>
    private static readonly HashSet<string> Enrollment = new(StringComparer.Ordinal)
    {
        "GET /api/v1/auth/me",
        "POST /api/v1/auth/2fa/setup",
        "POST /api/v1/auth/2fa/verify",
    };

    /// <summary>State-changing endpoints a Viewer may call on its own account.</summary>
    private static readonly HashSet<string> SelfService = new(StringComparer.Ordinal)
    {
        "POST /api/v1/auth/2fa/setup",
        "POST /api/v1/auth/2fa/verify",
        "POST /api/v1/auth/2fa/recovery-codes",
        // The user's own passkeys (10c-1).
        "POST /api/v1/auth/passkeys/options",
        "POST /api/v1/auth/passkeys",
        "PATCH /api/v1/auth/passkeys/AAAA",
        "POST /api/v1/auth/passkeys/AAAA/remove",
    };

    /// <summary>POST endpoints that compute without changing anything: open to a Viewer (ScheduleTests).</summary>
    private static readonly HashSet<string> Computations = new(StringComparer.Ordinal)
    {
        "POST /api/v1/schedules/preview",
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Anonymous_ReachesOnlyThePublicEndpoints()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        await TestUsers.CreateAsync(factory);
        using var client = ApiClient.For(factory);
        await client.FetchXsrfTokenAsync();

        foreach (var endpoint in ApiEndpoints(factory).Where(e => !Public.Contains(e)))
        {
            using var response = await SendAsync(client, endpoint);
            response.StatusCode.Should().Be(HttpStatusCode.Unauthorized, endpoint);
        }
    }

    [Fact]
    public async Task PasswordOnlySession_ReachesNothingButEnrolment()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        var user = await TestUsers.CreateAsync(factory, enrolled: false);
        using var client = ApiClient.For(factory);
        using (var login = await client.LoginAsync(user.UserName, user.Password))
        {
            login.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        var checkedEndpoints = 0;
        foreach (var endpoint in ApiEndpoints(factory).Where(e => !Public.Contains(e) && !Enrollment.Contains(e)))
        {
            using var response = await SendAsync(client, endpoint);
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden, endpoint);
            checkedEndpoints++;
        }

        checkedEndpoints.Should().BePositive();

        // Setup endpoints are public but closed once an account exists.
        foreach (var endpoint in Public.Where(e => e.Contains("/setup/", StringComparison.Ordinal)))
        {
            using var response = await SendAsync(client, endpoint);
            response.StatusCode.Should().Be(HttpStatusCode.NotFound, endpoint);
        }
    }

    [Fact]
    public async Task Viewer_CanRead_ButChangesNothing()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        var viewer = await TestUsers.CreateAsync(factory, Roles.Viewer);
        using var client = ApiClient.For(factory);
        await client.SignInAsync(viewer);

        using (var audit = await client.GetAsync("/api/v1/audit"))
        {
            audit.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        foreach (var endpoint in ApiEndpoints(factory).Where(e => !e.StartsWith("GET ", StringComparison.Ordinal) && !Public.Contains(e) && !SelfService.Contains(e) && !Computations.Contains(e)))
        {
            using var response = await SendAsync(client, endpoint);
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden, endpoint);
        }
    }

    [Fact]
    public async Task EveryAnonymousEndpoint_IsDeclaredPublic_AndTheListsAreNotStale()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        using var client = factory.CreateClient();
        var endpoints = RouteEndpoints(factory).ToList();
        var names = endpoints.Select(e => e.Name).ToHashSet(StringComparer.Ordinal);

        var anonymous = endpoints.Where(e => e.Endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null).Select(e => e.Name);
        anonymous.Should().BeSubsetOf(Public, "an [AllowAnonymous] endpoint must be reviewed and listed here");
        Public.Concat(Enrollment).Concat(SelfService).Should().BeSubsetOf(names);
    }

    private static IEnumerable<string> ApiEndpoints(ServerFactory factory) =>
        RouteEndpoints(factory).Select(e => e.Name).Order(StringComparer.Ordinal);

    /// <summary>"METHOD /api/v1/..." for each API endpoint, catch-all 404 route excluded.</summary>
    private static IEnumerable<(string Name, RouteEndpoint Endpoint)> RouteEndpoints(ServerFactory factory)
    {
        var source = factory.Services.GetRequiredService<EndpointDataSource>();
        foreach (var endpoint in source.Endpoints.OfType<RouteEndpoint>())
        {
            // Route parameters get sample values that keep the endpoint reachable here: {slot} (brand images) and
            // {id:guid} and {restoreId:guid} (an entity that does not exist: authorization is decided before the lookup),
            // {snapshotId} (07a-1: a well-formed id, checked before the job is looked up), and the ids of 07b's
            // operations ({testId:guid}, {operationId:guid}, {deletionId:guid}), the notification channels and rules of 08a, and
            // {passkeyId} (10c-1: a well-formed credential id of nobody).
            var pattern = "/" + endpoint.RoutePattern.RawText!.TrimStart('/')
                .Replace("{slot}", "light", StringComparison.Ordinal)
                .Replace("{id:guid}", "00000000-0000-0000-0000-000000000001", StringComparison.Ordinal)
                .Replace("{restoreId:guid}", "00000000-0000-0000-0000-000000000002", StringComparison.Ordinal)
                .Replace("{snapshotId}", "aaaaaaaa", StringComparison.Ordinal)
                .Replace("{testId:guid}", "00000000-0000-0000-0000-000000000003", StringComparison.Ordinal)
                .Replace("{operationId:guid}", "00000000-0000-0000-0000-000000000004", StringComparison.Ordinal)
                .Replace("{deletionId:guid}", "00000000-0000-0000-0000-000000000005", StringComparison.Ordinal)
                .Replace("{channelId:guid}", "00000000-0000-0000-0000-000000000006", StringComparison.Ordinal)
                .Replace("{ruleId:guid}", "00000000-0000-0000-0000-000000000007", StringComparison.Ordinal)
                .Replace("{notificationEvent}", "runFailed", StringComparison.Ordinal)
                .Replace("{locale}", "fr", StringComparison.Ordinal)
                .Replace("{kind}", "email", StringComparison.Ordinal)
                .Replace("{passkeyId}", "AAAA", StringComparison.Ordinal);
            if (!pattern.StartsWith("/api/v1/", StringComparison.Ordinal))
            {
                continue;
            }

            pattern.Should().NotContain("{", "route parameters need sample values in this test");
            foreach (var method in endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? [])
            {
                yield return ($"{method} {pattern}", endpoint);
            }
        }
    }

    private static async Task<HttpResponseMessage> SendAsync(ApiClient client, string endpoint)
    {
        var (method, path) = (endpoint[..endpoint.IndexOf(' ', StringComparison.Ordinal)], endpoint[(endpoint.IndexOf(' ', StringComparison.Ordinal) + 1)..]);
        if (method == HttpMethods.Get)
        {
            return await client.GetAsync(path);
        }

        using var request = new HttpRequestMessage(new HttpMethod(method), new Uri(path, UriKind.Relative))
        {
            Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json"),
        };
        return await client.Http.SendAsync(request, Ct);
    }
}
