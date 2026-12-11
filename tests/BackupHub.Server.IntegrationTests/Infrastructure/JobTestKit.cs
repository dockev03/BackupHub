using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BackupHub.Application.Agents;
using BackupHub.Domain.Agents;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Security;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BackupHub.Server.IntegrationTests.Infrastructure;

/// <summary>A server with Kestrel (agents port and plain HTTP UI), agents with declared roots and destinations, for the 04b tests.</summary>
public static class JobTestKit
{
    public const string ClientId = "1234-abc.apps.googleusercontent.com";
    public const string ClientSecret = "GOCSPX-super-secret-value";
    public const string AccessToken = "ya29.pasted-access";
    public const string RefreshToken = "1//pasted-refresh";

    public static readonly string PastedToken =
        $$"""{"access_token":"{{AccessToken}}","token_type":"Bearer","refresh_token":"{{RefreshToken}}","expiry":"2099-01-01T00:00:00Z"}""";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task<ServerFactory> StartAsync(PostgresFixture postgres, IDictionary<string, string?>? extra = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["BackupHub:Ui:AllowInsecureHttp"] = "true",
            ["BackupHub:Ui:HttpsPort"] = string.Empty,
        };
        foreach (var (key, value) in extra ?? new Dictionary<string, string?>())
        {
            settings[key] = value;
        }

        var factory = await ServerFactory.CreateAsync(postgres, settings);
        factory.StartKestrel();
        return factory;
    }

    public static async Task<(ApiClient Client, TestUser User)> SignedInAsync(ServerFactory factory, string role = Roles.Admin, Guid? tenantId = null)
    {
        var user = await TestUsers.CreateAsync(factory, role, tenantId: tenantId);
        var client = ApiClient.ForUrl(new Uri($"http://127.0.0.1:{factory.HttpPort}"));
        await client.SignInAsync(user);
        return (client, user);
    }

    /// <summary>Enrolls an agent, then records what its Hello would declare: the platform, the roots and the hooks.</summary>
    public static async Task<EnrolledTestAgent> AgentAsync(
        ServerFactory factory,
        string os = "linux",
        string[]? roots = null,
        Guid? tenantId = null,
        string hostname = "vps-01",
        string[]? hooks = null)
    {
        var agent = await EnrolledTestAgent.EnrollAsync(factory, tenantId, hostname);
        await using var scope = TestTenants.Scope(factory, tenantId);
        var description = AgentDescription.TryCreate(hostname, os, "1", "x64", "0.4.0", "0.20.0", "1.76.0", out _)!;
        var configuration = AgentLocalConfiguration.TryCreate(roots ?? ["/srv"], hooks ?? [], out _)!;
        (await scope.ServiceProvider.GetRequiredService<IAgentPresence>().HelloAsync(agent.AgentId, description, configuration, Ct)).Should().BeTrue();
        return agent;
    }

    public static async Task<Guid> DestinationAsync(ApiClient admin, bool connected = true, string name = "Drive", string? rootFolder = null)
    {
        using var created = await admin.PostAsync("/api/v1/destinations", new { name, rootFolder, clientId = ClientId, clientSecret = ClientSecret });
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var id = (await JsonOf(created)).GetProperty("id").GetGuid();
        if (connected)
        {
            using var token = await admin.SendAsync(HttpMethod.Put, $"/api/v1/destinations/{id}/token", new { token = PastedToken });
            token.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        return id;
    }

    /// <summary>The typed path sources of a job request (<c>{"type":"path","path":...}</c>).</summary>
    public static object[] Paths(params string[] paths) => [.. paths.Select(path => new { type = "path", path })];

    public static Task<HttpResponseMessage> PostJobAsync(ApiClient admin, Guid agentId, Guid destinationId, string name = "Documents", string[]? sources = null, string[]? excludes = null) =>
        admin.PostAsync("/api/v1/jobs", new { agentId, destinationId, name, sources = Paths(sources ?? ["/srv/docs"]), excludes = excludes ?? [] });

    /// <summary>Creates a job and returns the response body (job, and repository when created).</summary>
    public static async Task<JsonElement> JobAsync(ApiClient admin, Guid agentId, Guid destinationId, string name = "Documents", string[]? sources = null)
    {
        using var response = await PostJobAsync(admin, agentId, destinationId, name, sources);
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return await JsonOf(response);
    }

    public static async Task<JsonElement> JsonOf(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    public static async Task<string?> CodeOf(HttpResponseMessage response) =>
        (await JsonOf(response)).TryGetProperty("code", out var code) ? code.GetString() : null;

    public static async Task<List<AuditEntry>> AuditAsync(ServerFactory factory, AuditAction action, Guid? tenantId = null)
    {
        await using var scope = TestTenants.Scope(factory, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<BackupHubDbContext>();
        return await db.AuditEntries.AsNoTracking().Where(e => e.Action == action).OrderBy(e => e.Id).ToListAsync(Ct);
    }
}
