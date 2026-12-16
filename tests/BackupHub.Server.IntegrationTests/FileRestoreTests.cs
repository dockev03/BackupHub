using System.Net;
using System.Text.Json;
using BackupHub.Contracts.V1;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Security;
using BackupHub.Server.IntegrationTests.Infrastructure;
using Grpc.Core;
using static BackupHub.Server.IntegrationTests.Infrastructure.JobTestKit;

namespace BackupHub.Server.IntegrationTests;

/// <summary>
/// Phase 07, sub-step 07a-2 (F21, F25): <c>POST /api/v1/jobs/{id}/snapshots/{snapshotId}/restore</c> sends
/// <c>RestoreFiles</c> (ids and snapshot paths, never a target folder) to the job's agent or, with a TOTP code, to
/// another agent of the tenant. Only the target agent gets the secrets of the source repository, once, while the
/// restore waits or runs, without any database password (S5). Requests, secrets and ends are audited (S7); another
/// tenant's job is not found (S19).
/// </summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class FileRestoreTests(PostgresFixture postgres)
{
    private const string Url = "/api/v1/file-restores";
    private const string Snapshot = "0a1b2c3d";
    private static readonly string[] Selected = ["/srv/docs/a.txt", "/srv/docs/sub", "/srv/docs/a.txt"];
    private static readonly string[] Pattern = ["/srv/*"];
    private static readonly string[] Root = ["/"];
    private static readonly string[] Dotted = ["/srv/../etc"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record Setup(ServerFactory Factory, ApiClient Admin, TestUser User, EnrolledTestAgent Agent, Guid JobId) : IAsyncDisposable
    {
        public string RestoreUrl(string snapshot = Snapshot) => $"/api/v1/jobs/{JobId}/snapshots/{snapshot}/restore";

        public async ValueTask DisposeAsync()
        {
            Admin.Dispose();
            Agent.Dispose();
            await Factory.DisposeAsync();
        }
    }

    private static async Task<Setup> ArrangeAsync(PostgresFixture postgres)
    {
        var factory = await StartAsync(postgres);
        var (admin, user) = await SignedInAsync(factory);
        var agent = await AgentAsync(factory);
        var destination = await DestinationAsync(admin);
        var job = await JobAsync(admin, agent.AgentId, destination, sources: ["/srv/docs"]);
        return new Setup(factory, admin, user, agent, job.GetProperty("job").GetProperty("id").GetGuid());
    }

    private static CommandResponse Accepted(ServerMessage request) => new()
    {
        CorrelationId = request.CorrelationId,
        Status = ResponseStatus.Ok,
        RunAccepted = new RunAccepted { RunId = request.RestoreFiles.RestoreId },
    };

    private static JobEvent Event(ServerMessage request, JobEventType type, string directory = "/var/restore/20261211-100000-0a1b2c3d") => new()
    {
        RunId = request.RestoreFiles.RestoreId,
        JobId = request.RestoreFiles.JobId,
        Type = type,
        Trigger = RunTrigger.FileRestore,
        TimestampUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        RestoreDirectory = directory,
    };

    /// <summary>Posts the restore, answers it as the target agent would, and returns the request it received with the HTTP answer.</summary>
    private static async Task<(ServerMessage Request, HttpResponseMessage Response)> RestoreAsync(
        Setup setup, FakeAgent target, object body, Func<ServerMessage, CommandResponse>? answer = null)
    {
        var call = setup.Admin.PostAsync(setup.RestoreUrl(), body);
        var next = target.NextRequestAsync(ServerMessage.PayloadOneofCase.RestoreFiles);
        if (await Task.WhenAny(call, next) == call)
        {
            // Answered before reaching the agent: show why.
            var early = await call;
            early.StatusCode.Should().Be(HttpStatusCode.Accepted, await early.Content.ReadAsStringAsync(Ct));
        }

        var request = await next;
        await target.AnswerAsync((answer ?? Accepted)(request));
        return (request, await call);
    }

    private static async Task<JsonElement> RestoreOf(Setup setup, string restoreId) =>
        await JsonOf(await setup.Admin.GetAsync($"{Url}/{restoreId}"));

    private static async Task EventuallyAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!await condition())
        {
            DateTime.UtcNow.Should().BeBefore(deadline, "the condition should be met within 10 s");
            await Task.Delay(50, Ct);
        }
    }

    private static Task<GetJobSecretsResponse> SecretsAsync(EnrolledTestAgent agent, ServerFactory factory, string restoreId)
    {
        var client = agent.Connect(factory);
        return client.Gateway.GetRestoreSecretsAsync(new GetRestoreSecretsRequest { RestoreId = restoreId }, cancellationToken: Ct).ResponseAsync;
    }

    [Fact]
    public async Task OnTheJobsAgent_TheRestoreCarriesPathsOnly_GetsTheSecretsOnce_AndIsAuditedToItsEnd()
    {
        await using var setup = await ArrangeAsync(postgres);
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);

        var (request, response) = await RestoreAsync(setup, agent, new { paths = Selected });

        response.StatusCode.Should().Be(HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync(Ct));
        var restore = request.RestoreFiles;
        restore.JobId.Should().Be(setup.JobId.ToString());
        restore.SnapshotId.Should().Be(Snapshot);
        restore.Paths.Should().Equal("/srv/docs/a.txt", "/srv/docs/sub");
        var accepted = await JsonOf(response);
        accepted.GetProperty("id").GetString().Should().Be(restore.RestoreId);
        accepted.GetProperty("status").GetString().Should().Be("pending");
        accepted.GetProperty("crossAgent").GetBoolean().Should().BeFalse();
        response.Headers.Location!.ToString().Should().Be($"{Url}/{restore.RestoreId}");

        var secrets = await SecretsAsync(setup.Agent, setup.Factory, restore.RestoreId);
        secrets.ResticPassword.Should().NotBeEmpty();
        secrets.Repository.Should().StartWith("rclone:").And.EndWith(setup.Agent.AgentId.ToString());
        secrets.DatabasePasswords.Should().BeEmpty();

        // Once only, even while the restore runs.
        var again = () => SecretsAsync(setup.Agent, setup.Factory, restore.RestoreId);
        (await again.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.PermissionDenied);

        await agent.SendAsync(new AgentMessage { JobEvent = Event(request, JobEventType.Started) });
        await EventuallyAsync(async () => (await RestoreOf(setup, restore.RestoreId)).GetProperty("status").GetString() == "running");
        (await RestoreOf(setup, restore.RestoreId)).GetProperty("restoreDirectory").GetString().Should().Be("/var/restore/20261211-100000-0a1b2c3d");
        var succeeded = Event(request, JobEventType.Succeeded, directory: "/elsewhere/moved");
        succeeded.Summary = new RunSummary { TotalFilesProcessed = 3, TotalBytesProcessed = 4096, DurationMs = 2000 };
        await agent.SendAsync(new AgentMessage { JobEvent = succeeded });
        await EventuallyAsync(async () => (await RestoreOf(setup, restore.RestoreId)).GetProperty("status").GetString() == "succeeded");
        var done = await RestoreOf(setup, restore.RestoreId);
        done.GetProperty("entriesRestored").GetInt64().Should().Be(3);
        done.GetProperty("bytesRestored").GetInt64().Should().Be(4096);
        done.GetProperty("restoreDirectory").GetString().Should().Be("/var/restore/20261211-100000-0a1b2c3d", "the first folder named is kept");
        done.GetProperty("paths").EnumerateArray().Select(p => p.GetString()).Should().Equal("/srv/docs/a.txt", "/srv/docs/sub");

        var requested = (await AuditAsync(setup.Factory, AuditAction.FileRestoreRequested)).Should().ContainSingle().Subject;
        requested.Success.Should().BeTrue();
        requested.GetDetails()["crossAgent"].Should().Be("false");
        requested.GetDetails()["pathCount"].Should().Be("2");
        requested.Details.Should().NotContain("/srv/docs");
        var issued = await AuditAsync(setup.Factory, AuditAction.RestoreSecretsIssued);
        issued.Select(e => e.Success).Should().Equal(true, false);
        issued.Should().OnlyContain(e => e.GetDetails()["kind"] == "file" && e.GetDetails()["crossAgent"] == "false");
        issued[1].GetDetails()["reason"].Should().Be("secrets_already_issued");
        var finished = (await AuditAsync(setup.Factory, AuditAction.FileRestoreFinished)).Should().ContainSingle().Subject;
        finished.Success.Should().BeTrue();
        finished.Target.Should().Be("/var/restore/20261211-100000-0a1b2c3d");
        (await JsonOf(await setup.Admin.GetAsync($"{Url}?jobId={setup.JobId}"))).EnumerateArray().Should().ContainSingle();
        (await JsonOf(await setup.Admin.GetAsync($"{Url}?agentId={Guid.NewGuid()}"))).EnumerateArray().Should().BeEmpty();
        setup.Factory.Logs.AllMessages.Should().NotContain(m => m.Contains(secrets.ResticPassword, StringComparison.Ordinal));
    }

    [Fact]
    public async Task OnAnotherAgent_TheCodeIsRequired_AndOnlyThatAgentGetsTheSourceRepository_EvenFromARevokedSource()
    {
        await using var setup = await ArrangeAsync(postgres);
        using var targetAgent = await AgentAsync(setup.Factory, hostname: "secours");
        await using var target = await FakeAgent.ConnectAsync(setup.Factory, targetAgent);

        using (var noCode = await setup.Admin.PostAsync(setup.RestoreUrl(), new { targetAgentId = targetAgent.AgentId }))
        {
            noCode.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await noCode.Content.ReadAsStringAsync(Ct)).Should().Contain("code");
        }

        using (var wrong = await setup.Admin.PostAsync(setup.RestoreUrl(), new { targetAgentId = targetAgent.AgentId, code = Totp.WrongCode(setup.User.AuthenticatorKey!) }))
        {
            wrong.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await CodeOf(wrong)).Should().Be("invalid_code");
        }

        // The machine of the job is lost: its agent is revoked, its repository stays readable from another agent.
        using (var revoke = await setup.Admin.PostAsync($"/api/v1/agents/{setup.Agent.AgentId}/revoke", new { code = setup.Admin.Code() }))
        {
            revoke.IsSuccessStatusCode.Should().BeTrue();
        }

        var (request, response) = await RestoreAsync(setup, target, new { targetAgentId = targetAgent.AgentId, code = Totp.Code(setup.User.AuthenticatorKey!) });

        response.StatusCode.Should().Be(HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync(Ct));
        (await JsonOf(response)).GetProperty("crossAgent").GetBoolean().Should().BeTrue();
        request.RestoreFiles.Paths.Should().BeEmpty();

        // A third agent gets nothing; the target gets the source repository (the job's agent's), once.
        using var neighbour = await AgentAsync(setup.Factory, hostname: "voisin");
        var foreign = () => SecretsAsync(neighbour, setup.Factory, request.RestoreFiles.RestoreId);
        (await foreign.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.PermissionDenied);
        var secrets = await SecretsAsync(targetAgent, setup.Factory, request.RestoreFiles.RestoreId);
        secrets.Repository.Should().EndWith(setup.Agent.AgentId.ToString());
        secrets.DatabasePasswords.Should().BeEmpty();

        // The events come from the target agent; another agent's are ignored.
        await using (var stranger = await FakeAgent.ConnectAsync(setup.Factory, neighbour))
        {
            await stranger.SendAsync(new AgentMessage { JobEvent = Event(request, JobEventType.Failed) });
        }

        var succeeded = Event(request, JobEventType.Succeeded);
        succeeded.Summary = new RunSummary { TotalFilesProcessed = 1, TotalBytesProcessed = 1 };
        await target.SendAsync(new AgentMessage { JobEvent = succeeded });
        await EventuallyAsync(async () => (await RestoreOf(setup, request.RestoreFiles.RestoreId)).GetProperty("status").GetString() == "succeeded");

        var requested = await AuditAsync(setup.Factory, AuditAction.FileRestoreRequested);
        requested.Select(e => (e.Success, e.GetDetails().GetValueOrDefault("reason"))).Should().Equal((false, "invalid_code"), (true, null));
        requested[1].GetDetails()["crossAgent"].Should().Be("true");
        requested[1].GetDetails()["targetAgentId"].Should().Be(targetAgent.AgentId.ToString());
        requested[1].GetDetails()["sourceAgentId"].Should().Be(setup.Agent.AgentId.ToString());
        requested.Should().NotContain(e => e.Details != null && e.Details.Contains(Totp.Code(setup.User.AuthenticatorKey!), StringComparison.Ordinal));
        var issued = await AuditAsync(setup.Factory, AuditAction.RestoreSecretsIssued);
        issued.Select(e => (e.Success, e.AgentId)).Should().Equal((false, neighbour.AgentId), (true, targetAgent.AgentId));
        issued[1].GetDetails()["crossAgent"].Should().Be("true");
        issued[1].GetDetails()["sourceAgentId"].Should().Be(setup.Agent.AgentId.ToString());
    }

    [Fact]
    public async Task Refusals_ComeBeforeTheAgent()
    {
        await using var setup = await ArrangeAsync(postgres);
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);
        using var revoked = await AgentAsync(setup.Factory, hostname: "ancien");
        (await setup.Admin.PostAsync($"/api/v1/agents/{revoked.AgentId}/revoke", new { code = setup.Admin.Code() })).IsSuccessStatusCode.Should().BeTrue();
        var code = Totp.Code(setup.User.AuthenticatorKey!);

        async Task Expect(string url, object body, HttpStatusCode status, string? errorCode)
        {
            using var response = await setup.Admin.PostAsync(url, body);
            response.StatusCode.Should().Be(status, await response.Content.ReadAsStringAsync(Ct));
            if (errorCode is not null)
            {
                (await CodeOf(response)).Should().Be(errorCode);
            }
        }

        await Expect(setup.RestoreUrl("latest"), new { }, HttpStatusCode.BadRequest, null);
        await Expect(setup.RestoreUrl("--target=x"), new { }, HttpStatusCode.BadRequest, null);
        await Expect(setup.RestoreUrl(), new { paths = Pattern }, HttpStatusCode.BadRequest, null);
        await Expect(setup.RestoreUrl(), new { paths = Root }, HttpStatusCode.BadRequest, null);
        await Expect(setup.RestoreUrl(), new { paths = Dotted }, HttpStatusCode.BadRequest, null);
        await Expect(setup.RestoreUrl(), new { paths = Enumerable.Range(0, 101).Select(i => $"/srv/f{i}").ToArray() }, HttpStatusCode.BadRequest, null);
        await Expect(setup.RestoreUrl(), new { targetAgentId = Guid.NewGuid(), code }, HttpStatusCode.NotFound, "restore_target_not_found");
        await Expect(setup.RestoreUrl(), new { targetAgentId = revoked.AgentId, code }, HttpStatusCode.Conflict, "agent_revoked");
        await Expect($"/api/v1/jobs/{Guid.NewGuid()}/snapshots/{Snapshot}/restore", new { }, HttpStatusCode.NotFound, null);

        var (viewer, _) = await SignedInAsync(setup.Factory, Roles.Viewer);
        using var _viewer = viewer;
        (await viewer.PostAsync(setup.RestoreUrl(), new { })).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // Another tenant: neither the job nor, from this tenant, an agent of the other one.
        var otherTenant = await TestTenants.CreateAsync(setup.Factory, "autre");
        var (stranger, _) = await SignedInAsync(setup.Factory, tenantId: otherTenant);
        using var _stranger = stranger;
        (await stranger.PostAsync(setup.RestoreUrl(), new { })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        using var foreignAgent = await AgentAsync(setup.Factory, hostname: "ailleurs", tenantId: otherTenant);
        await Expect(setup.RestoreUrl(), new { targetAgentId = foreignAgent.AgentId, code }, HttpStatusCode.NotFound, "restore_target_not_found");

        await agent.ShouldHaveReceivedNothingAsync("every request was refused by the server");
        (await AuditAsync(setup.Factory, AuditAction.FileRestoreRequested)).Should().HaveCount(9).And.OnlyContain(e => !e.Success);
        (await JsonOf(await setup.Admin.GetAsync(Url))).EnumerateArray().Should().BeEmpty();
    }

    [Fact]
    public async Task AnAgentWithoutRestoreDirectory_EndsTheRestoreFailed_WithItsReason()
    {
        await using var setup = await ArrangeAsync(postgres);
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);

        var (request, response) = await RestoreAsync(setup, agent, new { }, r => new CommandResponse
        {
            CorrelationId = r.CorrelationId,
            Status = ResponseStatus.ErrorDisabled,
            Message = "Restores are disabled on this agent: set restoreDirectory in agent.json.",
        });

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await CodeOf(response)).Should().Be("restore_disabled");
        var restore = await RestoreOf(setup, request.RestoreFiles.RestoreId);
        restore.GetProperty("status").GetString().Should().Be("failed");
        restore.GetProperty("message").GetString().Should().Contain("restoreDirectory");
        var secrets = () => SecretsAsync(setup.Agent, setup.Factory, request.RestoreFiles.RestoreId);
        (await secrets.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.PermissionDenied);
        (await AuditAsync(setup.Factory, AuditAction.FileRestoreRequested)).Should().ContainSingle().Which.GetDetails()["result"].Should().Be("Disabled");
    }

    [Fact]
    public async Task Cancel_SendsCancelRun_ToTheTargetAgent_ForARunningRestoreOnly()
    {
        await using var setup = await ArrangeAsync(postgres);
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);
        var (request, response) = await RestoreAsync(setup, agent, new { });
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var restoreId = request.RestoreFiles.RestoreId;
        var cancelUrl = $"{Url}/{restoreId}/cancel";

        (await setup.Admin.PostAsync($"{Url}/{Guid.NewGuid()}/cancel")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var (viewer, _) = await SignedInAsync(setup.Factory, Roles.Viewer);
        using var _viewer = viewer;
        (await viewer.PostAsync(cancelUrl)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await viewer.GetAsync($"{Url}/{restoreId}")).StatusCode.Should().Be(HttpStatusCode.OK);

        var cancel = setup.Admin.PostAsync(cancelUrl);
        var sent = await agent.NextRequestAsync(ServerMessage.PayloadOneofCase.CancelRun);
        sent.CancelRun.RunId.Should().Be(restoreId);
        await agent.AnswerAsync(new CommandResponse { CorrelationId = sent.CorrelationId, Status = ResponseStatus.Ok, Ack = new Ack() });
        (await cancel).StatusCode.Should().Be(HttpStatusCode.Accepted);

        await agent.SendAsync(new AgentMessage { JobEvent = Event(request, JobEventType.Cancelled) });
        await EventuallyAsync(async () => (await RestoreOf(setup, restoreId)).GetProperty("status").GetString() == "cancelled");
        (await RestoreOf(setup, restoreId)).GetProperty("restoreDirectory").GetString().Should().NotBeNull("what was written stays there");

        using (var ended = await setup.Admin.PostAsync(cancelUrl))
        {
            ended.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await CodeOf(ended)).Should().Be("restore_not_running");
        }

        (await AuditAsync(setup.Factory, AuditAction.FileRestoreCancelRequested)).Should().ContainSingle().Which.Success.Should().BeTrue();
        await agent.ShouldHaveReceivedNothingAsync("an ended restore is not cancelled");
    }
}
