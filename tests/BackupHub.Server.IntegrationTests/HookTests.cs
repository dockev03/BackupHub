using System.Net;
using System.Text.Json;
using BackupHub.Contracts.V1;
using BackupHub.Server.IntegrationTests.Infrastructure;
using static BackupHub.Server.IntegrationTests.Infrastructure.JobTestKit;

namespace BackupHub.Server.IntegrationTests;

/// <summary>
/// Phase 05, sub-step 05b: a job references hooks by the names its agent declared in <c>agent.json</c> (SECURITY.md S4);
/// any other name is refused when the job is saved, and the names reach the agent in its <c>JobDefinition</c>.
/// </summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class HookTests(PostgresFixture postgres)
{
    private static readonly string[] Declared = ["stop-stack", "restart-stack"];
    private static readonly object[] Docs = Paths("/srv/docs");

    private sealed record Setup(ServerFactory Factory, ApiClient Admin, EnrolledTestAgent Agent, Guid Destination) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Admin.Dispose();
            Agent.Dispose();
            await Factory.DisposeAsync();
        }
    }

    private async Task<Setup> SetupAsync()
    {
        var factory = await StartAsync(postgres);
        var (admin, _) = await SignedInAsync(factory);
        var agent = await AgentAsync(factory, hooks: Declared);
        return new Setup(factory, admin, agent, await DestinationAsync(admin));
    }

    private static Task<HttpResponseMessage> CreateAsync(Setup setup, object? hooks) =>
        setup.Admin.PostAsync("/api/v1/jobs", new { agentId = setup.Agent.AgentId, destinationId = setup.Destination, name = "Documents", sources = Docs, hooks });

    [Fact]
    public async Task APreHook_NotDeclaredInAgentJson_IsRefusedWhenTheJobIsSaved()
    {
        await using var setup = await SetupAsync();

        using var created = await CreateAsync(setup, new { preHook = "drop-database", postHook = "restart-stack" });

        created.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await JsonOf(created);
        body.GetProperty("code").GetString().Should().Be("hook_unknown");
        body.GetProperty("hooks").EnumerateArray().Select(h => h.GetString()).Should().Equal("drop-database");
        (await ListAsync(setup)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("/usr/bin/rm")]
    [InlineData("stop-stack; reboot")]
    [InlineData("-x")]
    public async Task AHookName_ThatLooksLikeACommand_IsInvalid(string name)
    {
        await using var setup = await SetupAsync();

        using var created = await CreateAsync(setup, new { preHook = name });

        created.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await JsonOf(created)).GetProperty("errors").TryGetProperty("hooks.preHook", out _).Should().BeTrue();
    }

    [Fact]
    public async Task DeclaredHooks_AreStored_SentToTheAgent_AndAnUpdateIsCheckedToo()
    {
        await using var setup = await SetupAsync();

        using var created = await CreateAsync(setup, new { preHook = "stop-stack", postHook = "restart-stack", continueOnPreHookFailure = true });
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var job = (await JsonOf(created)).GetProperty("job");
        var hooks = job.GetProperty("hooks");
        hooks.GetProperty("preHook").GetString().Should().Be("stop-stack");
        hooks.GetProperty("postHook").GetString().Should().Be("restart-stack");
        hooks.GetProperty("continueOnPreHookFailure").GetBoolean().Should().BeTrue();

        await using (var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent))
        {
            var message = await agent.NextRequestAsync(ServerMessage.PayloadOneofCase.SyncSchedule);
            await agent.AcknowledgeAsync(message);
            var definition = message.SyncSchedule.Jobs.Single();
            definition.PreHook.Should().Be("stop-stack");
            definition.PostHook.Should().Be("restart-stack");
            definition.ContinueOnPreHookFailure.Should().BeTrue();
        }

        var id = job.GetProperty("id").GetGuid();
        using var refused = await setup.Admin.SendAsync(HttpMethod.Put, $"/api/v1/jobs/{id}", new { name = "Documents", enabled = true, sources = Docs, hooks = new { postHook = "missing" } });
        (await CodeOf(refused)).Should().Be("hook_unknown");

        using var cleared = await setup.Admin.SendAsync(HttpMethod.Put, $"/api/v1/jobs/{id}", new { name = "Documents", enabled = true, sources = Docs });
        cleared.StatusCode.Should().Be(HttpStatusCode.OK);
        var none = (await JsonOf(cleared)).GetProperty("hooks");
        none.GetProperty("preHook").ValueKind.Should().Be(JsonValueKind.Null);
        none.GetProperty("postHook").ValueKind.Should().Be(JsonValueKind.Null);
        none.GetProperty("continueOnPreHookFailure").GetBoolean().Should().BeFalse();
    }

    private static async Task<List<JsonElement>> ListAsync(Setup setup)
    {
        using var response = await setup.Admin.GetAsync("/api/v1/jobs");
        return [.. (await JsonOf(response)).EnumerateArray()];
    }
}
