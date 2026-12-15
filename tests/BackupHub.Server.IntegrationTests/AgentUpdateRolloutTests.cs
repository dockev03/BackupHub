using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using BackupHub.Agent.Enrollment;
using BackupHub.Contracts.V1;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Security;
using BackupHub.Server.IntegrationTests.Infrastructure;
using static BackupHub.Server.IntegrationTests.Infrastructure.JobTestKit;

namespace BackupHub.Server.IntegrationTests;

/// <summary>
/// Phase 10, sub-step 10b-3 (F41, S11): the update of several agents by waves. The administrator asks once with a TOTP
/// code; the server asks the agents of a wave, waits for their updates to end, then asks the next wave. A failed update
/// halts the rollout (unless asked otherwise), an offline agent is skipped, an administrator may cancel, another tenant
/// sees nothing (S19) and a Viewer changes nothing.
/// </summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class AgentUpdateRolloutTests(PostgresFixture postgres)
{
    private const string Url = "/api/v1/agent-updates";
    private const string Rollouts = Url + "/rollouts";
    private const string Version = "99.0.0";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Rid
    {
        get
        {
            var info = AgentInfoFactory.Create();
            return BackupHub.Domain.Updates.AgentUpdatePackage.RidOf(info.Os, info.Arch);
        }
    }

    private sealed record Setup(ServerFactory Factory, ApiClient Admin, TestUser User, Guid PackageId) : IAsyncDisposable
    {
        public string Code => Totp.Code(User.AuthenticatorKey!);

        public async ValueTask DisposeAsync()
        {
            Admin.Dispose();
            await Factory.DisposeAsync();
        }
    }

    private static async Task<Setup> ArrangeAsync(PostgresFixture postgres)
    {
        // A one-second tick: the next wave goes out as soon as the previous updates ended.
        var factory = await StartAsync(postgres, new Dictionary<string, string?> { ["BackupHub:Updates:RolloutInterval"] = "00:00:01" });
        var (admin, user) = await SignedInAsync(factory);
        var packageId = await UploadAsync(admin, Rid);
        return new Setup(factory, admin, user, packageId);
    }

    private static string Signature(string rid) =>
        $"untrusted comment: signature from minisign secret key\nRUQAAAAAAAAAAA==\ntrusted comment: product=backuphub-agent version={Version} rid={rid}\nAAAAAAAAAA==\n";

    private static async Task<Guid> UploadAsync(ApiClient admin, string rid)
    {
        await admin.FetchXsrfTokenAsync();
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(Url + "/packages", UriKind.Relative)) { Content = new ByteArrayContent([0x7F, 0x45, 0x4C, 0x46, 1, 2, 3]) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Headers.Add("X-Package-Signature", Convert.ToBase64String(Encoding.UTF8.GetBytes(Signature(rid))));
        using var response = await admin.Http.SendAsync(request, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await JsonOf(response)).GetProperty("id").GetGuid();
    }

    private static async Task<(EnrolledTestAgent Agent, FakeAgent Online)> OnlineAsync(Setup setup, string hostname)
    {
        var agent = await AgentAsync(setup.Factory, hostname: hostname);
        return (agent, await FakeAgent.ConnectAsync(setup.Factory, agent, agentVersion: "0.4.0"));
    }

    private static Task<HttpResponseMessage> CreateAsync(Setup setup, object body) => setup.Admin.PostAsync(Rollouts, body);

    private static object Body(Setup setup, Guid[] agents, int waveSize = 5, bool pilot = true, bool halt = true) =>
        new { packageId = setup.PackageId, agentIds = agents, waveSize, pilotFirst = pilot, haltOnFailure = halt, code = setup.Code };

    private static async Task<Guid> RolloutAsync(Setup setup, object body)
    {
        using var response = await CreateAsync(setup, body);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await JsonOf(response)).GetProperty("id").GetGuid();
    }

    /// <summary>The agent receives its <c>UpdateAgent</c>, acknowledges it, and the id of its update is returned.</summary>
    private static async Task<string> ServeAsync(FakeAgent agent)
    {
        var request = await agent.NextRequestAsync(ServerMessage.PayloadOneofCase.UpdateAgent);
        await agent.AnswerAsync(new CommandResponse { CorrelationId = request.CorrelationId, Status = ResponseStatus.Ok, Ack = new Ack() });
        return request.UpdateAgent.UpdateId;
    }

    private static Task ReportAsync(FakeAgent agent, string updateId, UpdateState state, string reason = "") =>
        agent.SendAsync(new AgentMessage
        {
            UpdateEvent = new UpdateEvent
            {
                UpdateId = updateId,
                State = state,
                Version = "0.4.0",
                Reason = reason,
                TimestampUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            },
        });

    private static async Task<JsonElement> DetailAsync(Setup setup, Guid rolloutId) => await JsonOf(await setup.Admin.GetAsync($"{Rollouts}/{rolloutId}"));

    private static async Task<string?> StatusOfAsync(Setup setup, Guid rolloutId) => (await DetailAsync(setup, rolloutId)).GetProperty("status").GetString();

    private static async Task EventuallyAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!await condition())
        {
            DateTime.UtcNow.Should().BeBefore(deadline, "the condition should be met within 20 s");
            await Task.Delay(100, Ct);
        }
    }

    private static JsonElement TargetOf(JsonElement rollout, Guid agentId) =>
        rollout.GetProperty("targets").EnumerateArray().Single(t => t.GetProperty("agentId").GetGuid() == agentId);

    private static async Task<Guid> GroupWithAsync(ApiClient admin, params Guid[] agents)
    {
        using var created = await admin.PostAsync("/api/v1/agent-groups", new { name = "Serveurs" });
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var id = (await JsonOf(created)).GetProperty("id").GetGuid();
        foreach (var agent in agents)
        {
            (await admin.SendAsync(HttpMethod.Put, $"/api/v1/agents/{agent}/groups", new { ids = new[] { id } })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        return id;
    }

    [Fact]
    public async Task AGroup_IsUpdatedByWaves_ThePilotFirst_AndEachWaveWaitsForTheEndOfThePreviousOne()
    {
        await using var setup = await ArrangeAsync(postgres);
        var (a, agentA) = await OnlineAsync(setup, "agent-a");
        var (b, agentB) = await OnlineAsync(setup, "agent-b");
        var (c, agentC) = await OnlineAsync(setup, "agent-c");
        using (a)
        using (b)
        using (c)
        await using (agentA)
        await using (agentB)
        await using (agentC)
        {
            var group = await GroupWithAsync(setup.Admin, a.AgentId, b.AgentId, c.AgentId);
            using var response = await CreateAsync(setup, new { packageId = setup.PackageId, groupId = group, waveSize = 5, code = setup.Code });
            response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
            response.Headers.CacheControl!.NoStore.Should().BeTrue();
            var created = await JsonOf(response);
            var rollout = created.GetProperty("id").GetGuid();
            created.GetProperty("status").GetString().Should().Be("running");
            created.GetProperty("waveCount").GetInt32().Should().Be(2);
            created.GetProperty("groupId").GetGuid().Should().Be(group);
            created.GetProperty("pilotFirst").GetBoolean().Should().BeTrue();
            created.GetProperty("haltOnFailure").GetBoolean().Should().BeTrue();
            created.GetProperty("counters").GetProperty("total").GetInt32().Should().Be(3);

            // Wave 0: the pilot (first by name) only. The others are not asked while it installs.
            var pilot = await ServeAsync(agentA);
            await ReportAsync(agentA, pilot, UpdateState.Downloading);
            await ReportAsync(agentA, pilot, UpdateState.Installing);
            // Wave 1 waits for the pilot (ShouldHaveReceivedNothingAsync ends the call: its state is read instead).
            await EventuallyAsync(async () => TargetOf(await DetailAsync(setup, rollout), a.AgentId).GetProperty("updateStatus").GetString() == "installing");
            var midway = await DetailAsync(setup, rollout);
            midway.GetProperty("status").GetString().Should().Be("running");
            TargetOf(midway, a.AgentId).GetProperty("state").GetString().Should().Be("started");
            TargetOf(midway, a.AgentId).GetProperty("updateStatus").GetString().Should().Be("installing");
            TargetOf(midway, b.AgentId).GetProperty("state").GetString().Should().Be("waiting");
            midway.GetProperty("counters").GetProperty("inProgress").GetInt32().Should().Be(1);
            midway.GetProperty("counters").GetProperty("waiting").GetInt32().Should().Be(2);

            await ReportAsync(agentA, pilot, UpdateState.Committed);

            // Wave 1: both at once.
            var updateB = await ServeAsync(agentB);
            var updateC = await ServeAsync(agentC);
            await ReportAsync(agentB, updateB, UpdateState.Committed);
            await EventuallyAsync(async () => await StatusOfAsync(setup, rollout) == "running" && (await DetailAsync(setup, rollout)).GetProperty("counters").GetProperty("succeeded").GetInt32() == 2);
            await ReportAsync(agentC, updateC, UpdateState.Committed);
            await EventuallyAsync(async () => await StatusOfAsync(setup, rollout) == "completed");

            var done = await DetailAsync(setup, rollout);
            done.GetProperty("counters").GetProperty("succeeded").GetInt32().Should().Be(3);
            done.GetProperty("finishedAt").ValueKind.Should().Be(JsonValueKind.String);
            done.GetProperty("targets").EnumerateArray().Select(t => t.GetProperty("wave").GetInt32()).Should().Equal(0, 1, 1);

            // Listed without the targets, and each agent's own update is in the history.
            var listed = await JsonOf(await setup.Admin.GetAsync(Rollouts));
            listed.GetArrayLength().Should().Be(1);
            listed[0].TryGetProperty("targets", out var targets).Should().BeTrue();
            targets.ValueKind.Should().Be(JsonValueKind.Null);
            (await JsonOf(await setup.Admin.GetAsync($"{Url}?agentId={a.AgentId}"))).GetArrayLength().Should().Be(1);

            // Audit (S7): the request once, each agent's request with the rollout, the end once; never the code.
            var requested = (await AuditAsync(setup.Factory, AuditAction.AgentUpdateRolloutRequested)).Should().ContainSingle().Subject;
            requested.Success.Should().BeTrue();
            requested.GetDetails()["rolloutId"].Should().Be(rollout.ToString());
            requested.GetDetails()["agents"].Should().Be("3");
            (await AuditAsync(setup.Factory, AuditAction.AgentUpdateRequested)).Should().HaveCount(3)
                .And.OnlyContain(e => e.Success && e.GetDetails()["rolloutId"] == rollout.ToString());
            var finished = (await AuditAsync(setup.Factory, AuditAction.AgentUpdateRolloutFinished)).Should().ContainSingle().Subject;
            finished.Success.Should().BeTrue();
            finished.GetDetails()["status"].Should().Be("Completed");
            finished.GetDetails()["succeeded"].Should().Be("3");
            (await AuditAsync(setup.Factory, AuditAction.AgentUpdateRolloutRequested))
                .Select(e => e.GetDetails().Values.Concat([e.Target ?? string.Empty]).ToList())
                .Should().AllSatisfy(values => values.Should().NotContain(setup.Code));
        }
    }

    [Fact]
    public async Task AFailedUpdate_HaltsTheRollout_TheWavesNotSentAreSkipped_AndNoOtherAgentIsAsked()
    {
        await using var setup = await ArrangeAsync(postgres);
        var (a, agentA) = await OnlineAsync(setup, "agent-a");
        var (b, agentB) = await OnlineAsync(setup, "agent-b");
        var (c, agentC) = await OnlineAsync(setup, "agent-c");
        using (a)
        using (b)
        using (c)
        await using (agentA)
        await using (agentB)
        await using (agentC)
        {
            var rollout = await RolloutAsync(setup, Body(setup, [a.AgentId, b.AgentId, c.AgentId]));
            var pilot = await ServeAsync(agentA);
            await ReportAsync(agentA, pilot, UpdateState.Rejected, "invalid_signature");

            await EventuallyAsync(async () => await StatusOfAsync(setup, rollout) == "halted");
            var halted = await DetailAsync(setup, rollout);
            halted.GetProperty("reason").GetString().Should().Be("update_failed");
            TargetOf(halted, a.AgentId).GetProperty("updateStatus").GetString().Should().Be("rejected");
            TargetOf(halted, a.AgentId).GetProperty("updateReason").GetString().Should().Be("invalid_signature");
            foreach (var skipped in new[] { b.AgentId, c.AgentId })
            {
                TargetOf(halted, skipped).GetProperty("state").GetString().Should().Be("skipped");
                TargetOf(halted, skipped).GetProperty("skipReason").GetString().Should().Be("rollout_halted");
            }

            var counters = halted.GetProperty("counters");
            counters.GetProperty("failed").GetInt32().Should().Be(1);
            counters.GetProperty("skipped").GetInt32().Should().Be(2);
            counters.GetProperty("waiting").GetInt32().Should().Be(0);

            await Task.Delay(TimeSpan.FromSeconds(2.5), Ct);
            await agentB.ShouldHaveReceivedNothingAsync("a halted rollout asks nobody more");
            await agentC.ShouldHaveReceivedNothingAsync("a halted rollout asks nobody more");
            var finished = (await AuditAsync(setup.Factory, AuditAction.AgentUpdateRolloutFinished)).Should().ContainSingle().Subject;
            finished.Success.Should().BeFalse();
            finished.GetDetails()["status"].Should().Be("Halted");
            finished.GetDetails()["reason"].Should().Be("update_failed");
        }
    }

    [Fact]
    public async Task WithoutHaltOnFailure_TheRolloutGoesOn_AndEndsCompletedWithItsFailure()
    {
        await using var setup = await ArrangeAsync(postgres);
        var (a, agentA) = await OnlineAsync(setup, "agent-a");
        var (b, agentB) = await OnlineAsync(setup, "agent-b");
        using (a)
        using (b)
        await using (agentA)
        await using (agentB)
        {
            var rollout = await RolloutAsync(setup, Body(setup, [a.AgentId, b.AgentId], waveSize: 1, pilot: false, halt: false));
            var first = await ServeAsync(agentA);
            await ReportAsync(agentA, first, UpdateState.RolledBack, "no_reconnection");
            var second = await ServeAsync(agentB);
            await ReportAsync(agentB, second, UpdateState.Committed);

            await EventuallyAsync(async () => await StatusOfAsync(setup, rollout) == "completed");
            var counters = (await DetailAsync(setup, rollout)).GetProperty("counters");
            counters.GetProperty("failed").GetInt32().Should().Be(1);
            counters.GetProperty("succeeded").GetInt32().Should().Be(1);
            (await AuditAsync(setup.Factory, AuditAction.AgentUpdateRolloutFinished)).Should().ContainSingle().Which.Success.Should().BeFalse();
        }
    }

    [Fact]
    public async Task AnOfflineAgent_IsSkipped_NotFailed_AndTheOthersAreUpdated()
    {
        await using var setup = await ArrangeAsync(postgres);
        var (online, agentOnline) = await OnlineAsync(setup, "agent-a");
        using var offline = await AgentAsync(setup.Factory, hostname: "agent-b");
        using (online)
        await using (agentOnline)
        {
            var rollout = await RolloutAsync(setup, Body(setup, [online.AgentId, offline.AgentId], pilot: false));
            var update = await ServeAsync(agentOnline);
            await ReportAsync(agentOnline, update, UpdateState.Committed);

            await EventuallyAsync(async () => await StatusOfAsync(setup, rollout) == "completed");
            var done = await DetailAsync(setup, rollout);
            TargetOf(done, offline.AgentId).GetProperty("state").GetString().Should().Be("skipped");
            TargetOf(done, offline.AgentId).GetProperty("skipReason").GetString().Should().Be("agent_offline");
            done.GetProperty("counters").GetProperty("skipped").GetInt32().Should().Be(1);
            done.GetProperty("counters").GetProperty("failed").GetInt32().Should().Be(0);
            (await AuditAsync(setup.Factory, AuditAction.AgentUpdateRolloutFinished)).Should().ContainSingle().Which.Success.Should().BeTrue();
        }
    }

    [Fact]
    public async Task Cancelling_StopsTheWavesNotSent_LetsTheUpdatesAlreadyAskedGoOn_AndFreesThePackageOnceTheyEnd()
    {
        await using var setup = await ArrangeAsync(postgres);
        var (a, agentA) = await OnlineAsync(setup, "agent-a");
        var (b, agentB) = await OnlineAsync(setup, "agent-b");
        using (a)
        using (b)
        await using (agentA)
        await using (agentB)
        {
            var rollout = await RolloutAsync(setup, Body(setup, [a.AgentId, b.AgentId]));
            var pilot = await ServeAsync(agentA);

            // The package is kept while the rollout runs.
            using (var blocked = await setup.Admin.SendAsync(HttpMethod.Delete, $"{Url}/packages/{setup.PackageId}"))
            {
                blocked.StatusCode.Should().Be(HttpStatusCode.Conflict);
                (await CodeOf(blocked)).Should().Be("package_in_use");
            }

            using (var cancelled = await setup.Admin.PostAsync($"{Rollouts}/{rollout}/cancel", new { }))
            {
                cancelled.StatusCode.Should().Be(HttpStatusCode.OK, await cancelled.Content.ReadAsStringAsync(Ct));
                var body = await JsonOf(cancelled);
                body.GetProperty("status").GetString().Should().Be("cancelled");
                body.GetProperty("reason").GetString().Should().Be("cancelled");
                TargetOf(body, b.AgentId).GetProperty("skipReason").GetString().Should().Be("rollout_cancelled");
            }

            using (var again = await setup.Admin.PostAsync($"{Rollouts}/{rollout}/cancel", new { }))
            {
                again.StatusCode.Should().Be(HttpStatusCode.Conflict);
                (await CodeOf(again)).Should().Be("rollout_not_running");
            }

            // The pilot's update is not taken back: it still ends on its own.
            await ReportAsync(agentA, pilot, UpdateState.Committed);
            await EventuallyAsync(async () => (await JsonOf(await setup.Admin.GetAsync($"{Url}/{pilot}"))).GetProperty("status").GetString() == "succeeded");
            await Task.Delay(TimeSpan.FromSeconds(2.5), Ct);
            await agentB.ShouldHaveReceivedNothingAsync("a cancelled rollout asks nobody more");
            (await StatusOfAsync(setup, rollout)).Should().Be("cancelled");

            using var deleted = await setup.Admin.SendAsync(HttpMethod.Delete, $"{Url}/packages/{setup.PackageId}");
            deleted.StatusCode.Should().Be(HttpStatusCode.NoContent);
            (await AuditAsync(setup.Factory, AuditAction.AgentUpdateRolloutCancelled)).Should().ContainSingle().Which.GetDetails()["skipped"].Should().Be("1");
        }
    }

    [Fact]
    public async Task Requests_AreRefusedBeforeAnythingIsRecorded()
    {
        await using var setup = await ArrangeAsync(postgres);
        using var agent = await AgentAsync(setup.Factory, hostname: "agent-a");
        var agents = new[] { agent.AgentId };

        using (var noCode = await CreateAsync(setup, new { packageId = setup.PackageId, agentIds = agents }))
        {
            noCode.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        using (var wrong = await CreateAsync(setup, new { packageId = setup.PackageId, agentIds = agents, code = Totp.WrongCode(setup.User.AuthenticatorKey!) }))
        {
            wrong.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await CodeOf(wrong)).Should().Be("invalid_code");
        }

        foreach (var size in new[] { 0, 51 })
        {
            using var response = await CreateAsync(setup, Body(setup, agents, waveSize: size));
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        using (var noPackage = await CreateAsync(setup, new { agentIds = agents, code = setup.Code }))
        {
            noPackage.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        using (var unknownPackage = await CreateAsync(setup, new { packageId = Guid.NewGuid(), agentIds = agents, code = setup.Code }))
        {
            unknownPackage.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await CodeOf(unknownPackage)).Should().Be("package_not_found");
        }

        var group = await GroupWithAsync(setup.Admin, agent.AgentId);
        foreach (var body in new object[]
        {
            new { packageId = setup.PackageId, code = setup.Code },
            new { packageId = setup.PackageId, agentIds = agents, groupId = group, code = setup.Code },
            new { packageId = setup.PackageId, agentIds = new[] { Guid.NewGuid() }, code = setup.Code },
            new { packageId = setup.PackageId, groupId = Guid.NewGuid(), code = setup.Code },
        })
        {
            using var response = await CreateAsync(setup, body);
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync(Ct));
        }

        (await JsonOf(await setup.Admin.GetAsync(Rollouts))).GetArrayLength().Should().Be(0);
        var refused = await AuditAsync(setup.Factory, AuditAction.AgentUpdateRolloutRequested);
        refused.Should().NotBeEmpty().And.OnlyContain(e => !e.Success);
        refused.Select(e => e.GetDetails()["reason"]).Should().Contain(["invalid_code", "package_not_found", "invalid_targets"]);
    }

    [Fact]
    public async Task AgentsOfAnotherPlatform_AreSkippedAtOnce_AndWhenNoneCanTakeThePackageNothingIsCreated()
    {
        await using var setup = await ArrangeAsync(postgres);
        using var linux = await AgentAsync(setup.Factory, hostname: "agent-a");
        using var windows = await AgentAsync(setup.Factory, os: "windows", hostname: "agent-w");

        using (var none = await CreateAsync(setup, Body(setup, [windows.AgentId])))
        {
            none.StatusCode.Should().Be(HttpStatusCode.Conflict);
            var problem = await JsonOf(none);
            problem.GetProperty("code").GetString().Should().Be("no_eligible_agent");
            var skipped = problem.GetProperty("skipped");
            skipped[0].GetProperty("reason").GetString().Should().Be("package_wrong_platform");
        }

        var rollout = await RolloutAsync(setup, Body(setup, [linux.AgentId, windows.AgentId]));
        var detail = await DetailAsync(setup, rollout);
        TargetOf(detail, windows.AgentId).GetProperty("skipReason").GetString().Should().Be("package_wrong_platform");
        TargetOf(detail, linux.AgentId).GetProperty("state").GetString().Should().BeOneOf("waiting", "skipped");
        detail.GetProperty("waveCount").GetInt32().Should().Be(1);
        (await JsonOf(await setup.Admin.GetAsync($"{Url}?agentId={windows.AgentId}"))).GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task AViewer_ReadsButChangesNothing_AndAnotherTenantSeesNothing()
    {
        await using var setup = await ArrangeAsync(postgres);
        using var agent = await AgentAsync(setup.Factory, hostname: "agent-a");
        var rollout = await RolloutAsync(setup, Body(setup, [agent.AgentId]));

        var (viewer, _) = await SignedInAsync(setup.Factory, Roles.Viewer);
        using (viewer)
        {
            (await viewer.GetAsync(Rollouts)).StatusCode.Should().Be(HttpStatusCode.OK);
            (await viewer.GetAsync($"{Rollouts}/{rollout}")).StatusCode.Should().Be(HttpStatusCode.OK);
            (await viewer.PostAsync(Rollouts, Body(setup, [agent.AgentId]))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await viewer.PostAsync($"{Rollouts}/{rollout}/cancel", new { })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        var other = await TestTenants.CreateAsync(setup.Factory, "other");
        var (otherAdmin, otherUser) = await SignedInAsync(setup.Factory, Roles.Admin, other);
        using (otherAdmin)
        {
            (await JsonOf(await otherAdmin.GetAsync(Rollouts))).GetArrayLength().Should().Be(0);
            (await otherAdmin.GetAsync($"{Rollouts}/{rollout}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await otherAdmin.PostAsync($"{Rollouts}/{rollout}/cancel", new { })).StatusCode.Should().Be(HttpStatusCode.NotFound);
            using var cross = await otherAdmin.PostAsync(Rollouts, new { packageId = setup.PackageId, agentIds = new[] { agent.AgentId }, code = Totp.Code(otherUser.AuthenticatorKey!) });
            cross.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        // Nothing of the above changed it: it was not cancelled (its only agent is offline, so it may already be over).
        (await StatusOfAsync(setup, rollout)).Should().BeOneOf("running", "completed");
    }
}
