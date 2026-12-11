using System.Net;
using System.Text.Json;
using BackupHub.Contracts.V1;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Security;
using BackupHub.Infrastructure.Persistence;
using BackupHub.Server.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static BackupHub.Server.IntegrationTests.Infrastructure.JobTestKit;

namespace BackupHub.Server.IntegrationTests;

/// <summary>
/// Phase 06, sub-step 06a-3 (F01): <c>/api/v1/databases</c> keeps the database instances of the agents. A password is
/// stored encrypted and never returned; it only leaves in <c>GetJobSecrets</c> to the job's agent (S5, S9). Jobs name
/// instances of their own agent; the agent receives the instance's parameters with the job (S19).
/// </summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class DatabaseInstanceTests(PostgresFixture postgres)
{
    private const string Url = "/api/v1/databases";
    private const string DbPassword = "Db-Pa55word-Never-Shown";
    private static readonly string ContainerId = new('a', 64);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static object Local(Guid agentId, string name = "local-db", string? password = DbPassword) =>
        new { agentId, name, engine = "mariadb", mode = "local", username = "backup", password };

    private static async Task<JsonElement> CreateAsync(ApiClient admin, object body)
    {
        using var response = await admin.PostAsync(Url, body);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return await JsonOf(response);
    }

    private static async Task<string?> StoredPasswordAsync(ServerFactory factory, Guid id)
    {
        await using var scope = TestTenants.Scope(factory);
        var db = scope.ServiceProvider.GetRequiredService<BackupHubDbContext>();
        return (await db.DatabaseInstances.AsNoTracking().SingleAsync(i => i.Id == id, Ct)).EncryptedPassword;
    }

    private static Task<HttpResponseMessage> PostDatabaseJobAsync(ApiClient admin, Guid agentId, Guid destinationId, Guid instanceId, string[]? databases = null) =>
        admin.PostAsync("/api/v1/jobs", new
        {
            agentId,
            destinationId,
            name = "Bases",
            sources = new object[] { new { type = "path", path = "/srv/docs" }, new { type = "database", instanceId, databases = databases ?? ["shop"] } },
            excludes = Array.Empty<string>(),
        });

    [Fact]
    public async Task AnInstance_IsCreated_WithItsPasswordEncrypted_AndNeverReturned()
    {
        await using var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        using var _admin = admin;
        var (viewer, _) = await SignedInAsync(factory, Roles.Viewer);
        using var _viewer = viewer;
        using var agent = await AgentAsync(factory);

        var created = await CreateAsync(admin, Local(agent.AgentId));

        var id = created.GetProperty("id").GetGuid();
        created.GetProperty("engine").GetString().Should().Be("mariadb");
        created.GetProperty("mode").GetString().Should().Be("local");
        created.GetProperty("hasStoredPassword").GetBoolean().Should().BeTrue();
        created.TryGetProperty("password", out _).Should().BeFalse();
        var stored = await StoredPasswordAsync(factory, id);
        stored.Should().NotBeNullOrEmpty().And.NotContain(DbPassword);

        using var list = await viewer.GetAsync($"{Url}?agentId={agent.AgentId}");
        list.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await list.Content.ReadAsStringAsync(Ct);
        body.Should().Contain("local-db").And.NotContain(DbPassword);

        var entry = (await AuditAsync(factory, AuditAction.DatabaseInstanceCreated)).Should().ContainSingle().Subject;
        entry.Success.Should().BeTrue();
        entry.Details.Should().NotContain(DbPassword);
        factory.Logs.AllMessages.Should().NotContain(m => m.Contains(DbPassword, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Update_KeepsThePassword_UnlessReplacedOrRemoved()
    {
        await using var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        using var _admin = admin;
        using var agent = await AgentAsync(factory);
        var id = (await CreateAsync(admin, Local(agent.AgentId))).GetProperty("id").GetGuid();
        var first = await StoredPasswordAsync(factory, id);

        using (var kept = await admin.SendAsync(HttpMethod.Put, $"{Url}/{id}", new { name = "renamed", engine = "mariadb", mode = "local", username = "backup" }))
        {
            kept.StatusCode.Should().Be(HttpStatusCode.OK);
            (await JsonOf(kept)).GetProperty("hasStoredPassword").GetBoolean().Should().BeTrue();
        }

        (await StoredPasswordAsync(factory, id)).Should().Be(first);

        using (var removed = await admin.SendAsync(HttpMethod.Put, $"{Url}/{id}", new { name = "renamed", engine = "mariadb", mode = "local", removePassword = true }))
        {
            removed.StatusCode.Should().Be(HttpStatusCode.OK);
            (await JsonOf(removed)).GetProperty("hasStoredPassword").GetBoolean().Should().BeFalse();
        }

        (await StoredPasswordAsync(factory, id)).Should().BeNull();
        (await AuditAsync(factory, AuditAction.DatabaseInstanceUpdated)).Should().HaveCount(2);
    }

    [Fact]
    public async Task InvalidOrDuplicateInstances_AreRefused()
    {
        await using var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        using var _admin = admin;
        using var agent = await AgentAsync(factory);
        await CreateAsync(admin, Local(agent.AgentId));

        using (var duplicate = await admin.PostAsync(Url, Local(agent.AgentId, "LOCAL-DB")))
        {
            duplicate.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await CodeOf(duplicate)).Should().Be("name_taken");
        }

        using (var malicious = await admin.PostAsync(Url, new { agentId = agent.AgentId, name = "x", engine = "mysql", mode = "remote", host = "db;rm -rf /" }))
        {
            malicious.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        using (var unknown = await admin.PostAsync(Url, new { agentId = agent.AgentId, name = "x", engine = "sqlserver", mode = "local" }))
        {
            unknown.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        using (var notDiscovered = await admin.PostAsync(Url, new { agentId = agent.AgentId, name = "x", engine = "postgresql", mode = "dockerContainer", containerId = ContainerId, credentialsFromContainer = true }))
        {
            notDiscovered.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await CodeOf(notDiscovered)).Should().Be("container_not_discovered");
        }
    }

    [Fact]
    public async Task ADiscoveredContainer_BecomesAnInstance_WithItsCredentials()
    {
        await using var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        using var _admin = admin;
        using var enrolled = await EnrolledTestAgent.EnrollAsync(factory);
        await using var agent = await FakeAgent.ConnectAsync(factory, enrolled);
        var discover = admin.PostAsync($"/api/v1/agents/{enrolled.AgentId}/docker/discover");
        var sent = await agent.NextRequestAsync(ServerMessage.PayloadOneofCase.DiscoverDocker);
        var answer = new CommandResponse { CorrelationId = sent.CorrelationId, Status = ResponseStatus.Ok, DockerDiscovery = new DockerDiscoveryResult { DockerVersion = "27.3.1" } };
        answer.DockerDiscovery.Containers.Add(new DockerDatabaseContainer
        {
            ContainerId = ContainerId,
            Name = "shop-db-1",
            Image = "postgres:17",
            Engine = DbEngine.Postgresql,
            ComposeProject = "shop",
            Port = 5432,
            HasCredentials = true,
        });
        answer.DockerDiscovery.Containers.Add(new DockerDatabaseContainer { ContainerId = new string('b', 64), Name = "cache", Image = "redis:7", Engine = DbEngine.Redis, Port = 6379 });
        await agent.AnswerAsync(answer);
        (await discover).StatusCode.Should().Be(HttpStatusCode.OK);

        using var created = await admin.PostAsync($"{Url}/from-discovery", new { agentId = enrolled.AgentId, containerId = ContainerId });
        using var redis = await admin.PostAsync($"{Url}/from-discovery", new { agentId = enrolled.AgentId, containerId = new string('b', 64) });

        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var json = await JsonOf(created);
        json.GetProperty("name").GetString().Should().Be("shop-db-1");
        json.GetProperty("engine").GetString().Should().Be("postgresql");
        json.GetProperty("mode").GetString().Should().Be("dockerContainer");
        json.GetProperty("composeProject").GetString().Should().Be("shop");
        json.GetProperty("credentialsFromContainer").GetBoolean().Should().BeTrue();
        json.GetProperty("hasStoredPassword").GetBoolean().Should().BeFalse();
        // 06d: Redis is backed up too; this one has no credentials in its environment.
        redis.StatusCode.Should().Be(HttpStatusCode.Created);
        var redisJson = await JsonOf(redis);
        redisJson.GetProperty("engine").GetString().Should().Be("redis");
        redisJson.GetProperty("credentialsFromContainer").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task AJob_NamesInstancesOfItsAgent_AndTheAgentGetsTheirParametersAndPasswords()
    {
        await using var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        using var _admin = admin;
        using var agent = await AgentAsync(factory, hostname: "owner");
        using var neighbour = await AgentAsync(factory, hostname: "neighbour");
        var destination = await DestinationAsync(admin);
        var instanceId = (await CreateAsync(admin, Local(agent.AgentId))).GetProperty("id").GetGuid();
        var foreignInstance = (await CreateAsync(admin, Local(neighbour.AgentId))).GetProperty("id").GetGuid();

        using (var refused = await PostDatabaseJobAsync(admin, agent.AgentId, destination, foreignInstance))
        {
            refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await CodeOf(refused)).Should().Be("database_instance_unknown");
        }

        using var created = await PostDatabaseJobAsync(admin, agent.AgentId, destination, instanceId);
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var jobId = (await JsonOf(created)).GetProperty("job").GetProperty("id").GetGuid();
        var source = (await JsonOf(await admin.GetAsync($"/api/v1/jobs/{jobId}"))).GetProperty("sources")[1];
        source.GetProperty("type").GetString().Should().Be("database");
        source.GetProperty("instanceId").GetGuid().Should().Be(instanceId);
        source.TryGetProperty("path", out _).Should().BeFalse();

        await using (var fake = await FakeAgent.ConnectAsync(factory, agent))
        {
            var call = admin.PostAsync($"/api/v1/jobs/{jobId}/run");
            var request = await fake.NextRequestAsync(ServerMessage.PayloadOneofCase.RunJobNow);
            await fake.AnswerAsync(new CommandResponse { CorrelationId = request.CorrelationId, Status = ResponseStatus.Ok, RunAccepted = new RunAccepted { RunId = Guid.CreateVersion7().ToString() } });
            (await call).StatusCode.Should().Be(HttpStatusCode.Accepted);

            var database = request.RunJobNow.Job.Sources[1].Database;
            database.InstanceId.Should().Be(instanceId.ToString());
            database.Engine.Should().Be(DbEngine.Mariadb);
            database.Mode.Should().Be(DbAccessMode.Local);
            database.Username.Should().Be("backup");
            database.HasPassword.Should().BeTrue();
            database.Databases.Should().Equal("shop");
            request.ToString().Should().NotContain(DbPassword);
        }

        using var client = agent.Connect(factory);
        var secrets = await client.Gateway.GetJobSecretsAsync(new GetJobSecretsRequest { JobId = jobId.ToString(), RunId = Guid.NewGuid().ToString() }, cancellationToken: Ct).ResponseAsync;
        secrets.DatabasePasswords.Should().ContainSingle().Which.Should().Be(new KeyValuePair<string, string>(instanceId.ToString(), DbPassword));

        using (var inUse = await admin.SendAsync(HttpMethod.Delete, $"{Url}/{instanceId}"))
        {
            inUse.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await CodeOf(inUse)).Should().Be("database_instance_in_use");
        }

        (await admin.SendAsync(HttpMethod.Delete, $"{Url}/{foreignInstance}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await AuditAsync(factory, AuditAction.DatabaseInstanceDeleted)).Should().ContainSingle();
        factory.Logs.AllMessages.Should().NotContain(m => m.Contains(DbPassword, StringComparison.Ordinal));
    }

    /// <summary>
    /// 06d (F03): a SQLite instance is a file of the agent, sent as file_path; Redis and SQLite are saved whole, so a job
    /// naming databases of them is refused, and their restore is done by hand (409 restore_not_supported).
    /// </summary>
    [Fact]
    public async Task SqliteAndRedis_AreSavedWhole_AndTheAgentGetsTheSqliteFile()
    {
        await using var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        using var _admin = admin;
        using var agent = await AgentAsync(factory, hostname: "owner");
        var destination = await DestinationAsync(admin);
        var sqlite = await CreateAsync(admin, new { agentId = agent.AgentId, name = "app", engine = "sqlite", mode = "local", filePath = "/srv/app/app.db" });
        sqlite.GetProperty("engine").GetString().Should().Be("sqlite");
        sqlite.GetProperty("filePath").GetString().Should().Be("/srv/app/app.db");
        var sqliteId = sqlite.GetProperty("id").GetGuid();
        var redisId = (await CreateAsync(admin, new { agentId = agent.AgentId, name = "cache", engine = "redis", mode = "local", password = DbPassword }))
            .GetProperty("id").GetGuid();

        using (var relative = await admin.PostAsync(Url, new { agentId = agent.AgentId, name = "bad", engine = "sqlite", mode = "local", filePath = "app.db" }))
        {
            relative.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await JsonOf(relative)).GetProperty("errors").TryGetProperty("filePath", out _).Should().BeTrue();
        }

        foreach (var whole in new[] { sqliteId, redisId })
        {
            using var listing = await PostDatabaseJobAsync(admin, agent.AgentId, destination, whole, ["main"]);
            listing.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await JsonOf(listing)).GetProperty("errors").TryGetProperty("sources", out _).Should().BeTrue();
        }

        using var created = await PostDatabaseJobAsync(admin, agent.AgentId, destination, sqliteId, []);
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));
        var jobId = (await JsonOf(created)).GetProperty("job").GetProperty("id").GetGuid();
        await using (var fake = await FakeAgent.ConnectAsync(factory, agent))
        {
            var call = admin.PostAsync($"/api/v1/jobs/{jobId}/run");
            var request = await fake.NextRequestAsync(ServerMessage.PayloadOneofCase.RunJobNow);
            await fake.AnswerAsync(new CommandResponse { CorrelationId = request.CorrelationId, Status = ResponseStatus.Ok, RunAccepted = new RunAccepted { RunId = Guid.CreateVersion7().ToString() } });
            (await call).StatusCode.Should().Be(HttpStatusCode.Accepted);

            var database = request.RunJobNow.Job.Sources[1].Database;
            database.Engine.Should().Be(DbEngine.Sqlite);
            database.Mode.Should().Be(DbAccessMode.Local);
            database.FilePath.Should().Be("/srv/app/app.db");
            database.Databases.Should().BeEmpty();
            database.HasPassword.Should().BeFalse();
        }

        foreach (var (instance, database) in new[] { (sqliteId, "main"), (redisId, "_all") })
        {
            using var restore = await admin.PostAsync($"{Url}/{instance}/restore", new { jobId, database });
            restore.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await CodeOf(restore)).Should().Be("restore_not_supported");
        }

        factory.Logs.AllMessages.Should().NotContain(m => m.Contains(DbPassword, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnotherTenantsInstance_IsNotFound_AndViewersCannotChangeAnything()
    {
        await using var factory = await StartAsync(postgres);
        var otherTenant = await TestTenants.CreateAsync(factory, "autre");
        var (stranger, _) = await SignedInAsync(factory, tenantId: otherTenant);
        using var _stranger = stranger;
        using var foreignAgent = await AgentAsync(factory, tenantId: otherTenant, hostname: "foreign");
        var foreignId = (await CreateAsync(stranger, Local(foreignAgent.AgentId))).GetProperty("id").GetGuid();
        var (admin, _) = await SignedInAsync(factory);
        using var _admin = admin;
        var (viewer, _) = await SignedInAsync(factory, Roles.Viewer);
        using var _viewer = viewer;
        using var agent = await AgentAsync(factory);

        (await admin.GetAsync($"{Url}/{foreignId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await admin.SendAsync(HttpMethod.Delete, $"{Url}/{foreignId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await JsonOf(await admin.GetAsync(Url))).EnumerateArray().Should().BeEmpty();
        using (var foreign = await admin.PostAsync(Url, Local(foreignAgent.AgentId)))
        {
            foreign.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await CodeOf(foreign)).Should().Be("agent_not_found");
        }

        (await viewer.PostAsync(Url, Local(agent.AgentId))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
