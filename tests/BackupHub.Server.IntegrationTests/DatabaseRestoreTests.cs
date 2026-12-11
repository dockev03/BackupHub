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
/// Phase 06, sub-step 06b (F22): <c>POST /api/v1/databases/{id}/restore</c> sends <c>RestoreDatabase</c> to the
/// instance's agent, into a new database by default; over an existing database only with its name typed again and a
/// TOTP code (S1). The agent gets the secrets of a pending or running restore only, with the target's password alone
/// (S9). Requests, secrets and ends are audited (S7); another tenant's instance is not found (S19).
/// </summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class DatabaseRestoreTests(PostgresFixture postgres)
{
    private const string Url = "/api/v1/databases";
    private const string SourcePassword = "Source-Pa55word-Never-Shown";
    private const string TargetPassword = "Target-Pa55word-Never-Shown";
    private static readonly string[] ShopOnly = ["shop"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record Setup(ServerFactory Factory, ApiClient Admin, TestUser User, EnrolledTestAgent Agent, Guid SourceId, Guid TargetId, Guid JobId) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Admin.Dispose();
            Agent.Dispose();
            await Factory.DisposeAsync();
        }
    }

    private static async Task<Guid> InstanceAsync(ApiClient admin, Guid agentId, string name, string password, string engine = "mariadb")
    {
        using var response = await admin.PostAsync(Url, new { agentId, name, engine, mode = "local", username = "backup", password });
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await JsonOf(response)).GetProperty("id").GetGuid();
    }

    private static async Task<Setup> ArrangeAsync(PostgresFixture postgres)
    {
        var factory = await StartAsync(postgres);
        var (admin, user) = await SignedInAsync(factory);
        var agent = await AgentAsync(factory);
        var destination = await DestinationAsync(admin);
        var sourceId = await InstanceAsync(admin, agent.AgentId, "prod", SourcePassword);
        var targetId = await InstanceAsync(admin, agent.AgentId, "recette", TargetPassword);
        using var job = await admin.PostAsync("/api/v1/jobs", new
        {
            agentId = agent.AgentId,
            destinationId = destination,
            name = "Bases",
            sources = new object[] { new { type = "database", instanceId = sourceId, databases = ShopOnly } },
            excludes = Array.Empty<string>(),
        });
        job.StatusCode.Should().Be(HttpStatusCode.Created, await job.Content.ReadAsStringAsync(Ct));
        var jobId = (await JsonOf(job)).GetProperty("job").GetProperty("id").GetGuid();
        return new Setup(factory, admin, user, agent, sourceId, targetId, jobId);
    }

    private static CommandResponse Accepted(ServerMessage request) => new()
    {
        CorrelationId = request.CorrelationId,
        Status = ResponseStatus.Ok,
        RunAccepted = new RunAccepted { RunId = request.RestoreDatabase.RestoreId },
    };

    private static JobEvent Event(ServerMessage request, JobEventType type) => new()
    {
        RunId = request.RestoreDatabase.RestoreId,
        JobId = request.RestoreDatabase.JobId,
        Type = type,
        Trigger = RunTrigger.DatabaseRestore,
        TimestampUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
    };

    /// <summary>Posts the restore, answers it as the agent would, and returns the request the agent received with the HTTP answer.</summary>
    private static async Task<(ServerMessage Request, HttpResponseMessage Response)> RestoreAsync(Setup setup, FakeAgent agent, object body, Func<ServerMessage, CommandResponse>? answer = null)
    {
        var call = setup.Admin.PostAsync($"{Url}/{setup.SourceId}/restore", body);
        var next = agent.NextRequestAsync(ServerMessage.PayloadOneofCase.RestoreDatabase);
        if (await Task.WhenAny(call, next) == call)
        {
            // Answered before reaching the agent: show why.
            var early = await call;
            early.StatusCode.Should().Be(HttpStatusCode.Accepted, await early.Content.ReadAsStringAsync(Ct));
        }

        var request = await next;
        await agent.AnswerAsync((answer ?? Accepted)(request));
        return (request, await call);
    }

    private static async Task<JsonElement> RestoreOf(Setup setup, string restoreId) =>
        await JsonOf(await setup.Admin.GetAsync($"{Url}/restores/{restoreId}"));

    private static async Task EventuallyAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!await condition())
        {
            DateTime.UtcNow.Should().BeBefore(deadline, "the condition should be met within 10 s");
            await Task.Delay(50, Ct);
        }
    }

    [Fact]
    public async Task ARestore_GoesToANewDatabase_GetsTheTargetPasswordOnly_AndIsAuditedToItsEnd()
    {
        await using var setup = await ArrangeAsync(postgres);
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);

        var (request, response) = await RestoreAsync(setup, agent, new { jobId = setup.JobId, database = "shop", targetInstanceId = setup.TargetId });

        response.StatusCode.Should().Be(HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync(Ct));
        var restore = request.RestoreDatabase;
        var expectedName = $"shop_restore_{DateTimeOffset.UtcNow:yyyyMMdd}";
        restore.Database.Should().Be("shop");
        restore.Snapshot.Should().Be("latest");
        restore.SourceInstanceId.Should().Be(setup.SourceId.ToString());
        restore.Target.InstanceId.Should().Be(setup.TargetId.ToString());
        restore.Target.Databases.Should().BeEmpty();
        restore.TargetDatabase.Should().Be(expectedName);
        restore.Overwrite.Should().BeFalse();
        request.ToString().Should().NotContain(SourcePassword).And.NotContain(TargetPassword);
        var accepted = await JsonOf(response);
        accepted.GetProperty("id").GetString().Should().Be(restore.RestoreId);
        accepted.GetProperty("status").GetString().Should().Be("pending");

        using var client = setup.Agent.Connect(setup.Factory);
        var secrets = await client.Gateway.GetRestoreSecretsAsync(new GetRestoreSecretsRequest { RestoreId = restore.RestoreId }, cancellationToken: Ct).ResponseAsync;
        secrets.ResticPassword.Should().NotBeEmpty();
        secrets.Repository.Should().StartWith("rclone:");
        secrets.DatabasePasswords.Should().ContainSingle().Which.Should().Be(new KeyValuePair<string, string>(setup.TargetId.ToString(), TargetPassword));

        await agent.SendAsync(new AgentMessage { JobEvent = Event(request, JobEventType.Started) });
        var succeeded = Event(request, JobEventType.Succeeded);
        succeeded.Summary = new RunSummary { TotalBytesProcessed = 4096, DurationMs = 2000 };
        await agent.SendAsync(new AgentMessage { JobEvent = succeeded });
        await EventuallyAsync(async () => (await RestoreOf(setup, restore.RestoreId)).GetProperty("status").GetString() == "succeeded");
        var done = await RestoreOf(setup, restore.RestoreId);
        done.GetProperty("bytesRestored").GetInt64().Should().Be(4096);
        done.GetProperty("targetDatabase").GetString().Should().Be(expectedName);

        // Ended: no more secrets.
        var late = () => client.Gateway.GetRestoreSecretsAsync(new GetRestoreSecretsRequest { RestoreId = restore.RestoreId }, cancellationToken: Ct).ResponseAsync;
        (await late.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.PermissionDenied);

        (await AuditAsync(setup.Factory, AuditAction.DatabaseRestoreRequested)).Should().ContainSingle().Which.Success.Should().BeTrue();
        (await AuditAsync(setup.Factory, AuditAction.RestoreSecretsIssued)).Select(e => e.Success).Should().Equal(true, false);
        var finished = (await AuditAsync(setup.Factory, AuditAction.DatabaseRestoreFinished)).Should().ContainSingle().Subject;
        finished.Success.Should().BeTrue();
        finished.GetDetails()["restoreId"].Should().Be(restore.RestoreId);
        (await JsonOf(await setup.Admin.GetAsync($"{Url}/restores?instanceId={setup.TargetId}"))).EnumerateArray().Should().ContainSingle();
        setup.Factory.Logs.AllMessages.Should().NotContain(m => m.Contains(TargetPassword, StringComparison.Ordinal) || m.Contains(SourcePassword, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Overwriting_NeedsTheTypedName_AndTheCurrentCode()
    {
        await using var setup = await ArrangeAsync(postgres);
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);
        var restoreUrl = $"{Url}/{setup.SourceId}/restore";

        using (var unconfirmed = await setup.Admin.PostAsync(restoreUrl, new { jobId = setup.JobId, database = "shop", targetDatabase = "shop", overwrite = true, confirmDatabase = "shap", code = Totp.Code(setup.User.AuthenticatorKey!) }))
        {
            unconfirmed.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await unconfirmed.Content.ReadAsStringAsync(Ct)).Should().Contain("confirmDatabase");
        }

        using (var noCode = await setup.Admin.PostAsync(restoreUrl, new { jobId = setup.JobId, database = "shop", targetDatabase = "shop", overwrite = true, confirmDatabase = "shop" }))
        {
            noCode.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        using (var wrong = await setup.Admin.PostAsync(restoreUrl, new { jobId = setup.JobId, database = "shop", targetDatabase = "shop", overwrite = true, confirmDatabase = "shop", code = Totp.WrongCode(setup.User.AuthenticatorKey!) }))
        {
            wrong.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await CodeOf(wrong)).Should().Be("invalid_code");
        }

        // Over the source itself, without the overwrite: refused before the agent.
        using (var notConfirmed = await setup.Admin.PostAsync(restoreUrl, new { jobId = setup.JobId, database = "shop", targetDatabase = "shop" }))
        {
            notConfirmed.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await CodeOf(notConfirmed)).Should().Be("overwrite_required");
        }

        var (request, response) = await RestoreAsync(
            setup, agent, new { jobId = setup.JobId, database = "shop", snapshot = "0a1b2c3d", targetDatabase = "shop", overwrite = true, confirmDatabase = "shop", code = Totp.Code(setup.User.AuthenticatorKey!) });

        response.StatusCode.Should().Be(HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync(Ct));
        request.RestoreDatabase.Overwrite.Should().BeTrue();
        request.RestoreDatabase.TargetDatabase.Should().Be("shop");
        request.RestoreDatabase.Snapshot.Should().Be("0a1b2c3d");
        request.RestoreDatabase.Target.InstanceId.Should().Be(setup.SourceId.ToString());

        var audit = await AuditAsync(setup.Factory, AuditAction.DatabaseRestoreRequested);
        audit.Select(e => (e.Success, e.GetDetails().GetValueOrDefault("reason"))).Should().Equal((false, "invalid_code"), (false, "overwrite_required"), (true, null));
        audit.Should().NotContain(e => e.Details != null && e.Details.Contains(Totp.Code(setup.User.AuthenticatorKey!), StringComparison.Ordinal));
    }

    [Fact]
    public async Task ABusyAgent_EndsTheRestoreFailed_AndAnotherAgentGetsNoSecrets()
    {
        await using var setup = await ArrangeAsync(postgres);
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);

        var (request, response) = await RestoreAsync(setup, agent, new { jobId = setup.JobId, database = "shop" }, r => new CommandResponse
        {
            CorrelationId = r.CorrelationId,
            Status = ResponseStatus.ErrorBusy,
            Message = "A run or a restore is already in progress on this agent.",
        });

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await CodeOf(response)).Should().Be("run_in_progress");
        var restore = await RestoreOf(setup, request.RestoreDatabase.RestoreId);
        restore.GetProperty("status").GetString().Should().Be("failed");
        restore.GetProperty("message").GetString().Should().Contain("Busy");
        (await AuditAsync(setup.Factory, AuditAction.DatabaseRestoreRequested)).Should().ContainSingle().Which.Success.Should().BeFalse();

        using var neighbour = await AgentAsync(setup.Factory, hostname: "neighbour");
        using var client = neighbour.Connect(setup.Factory);
        var foreign = () => client.Gateway.GetRestoreSecretsAsync(new GetRestoreSecretsRequest { RestoreId = request.RestoreDatabase.RestoreId }, cancellationToken: Ct).ResponseAsync;
        (await foreign.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.PermissionDenied);
    }

    [Fact]
    public async Task Refusals_ComeBeforeTheAgent()
    {
        await using var setup = await ArrangeAsync(postgres);
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);
        using var neighbour = await AgentAsync(setup.Factory, hostname: "neighbour");
        var foreignInstance = await InstanceAsync(setup.Admin, neighbour.AgentId, "ailleurs", TargetPassword);
        var postgresInstance = await InstanceAsync(setup.Admin, setup.Agent.AgentId, "pg", TargetPassword, engine: "postgresql");
        var restoreUrl = $"{Url}/{setup.SourceId}/restore";

        async Task Expect(object body, HttpStatusCode status, string? code)
        {
            using var response = await setup.Admin.PostAsync(restoreUrl, body);
            response.StatusCode.Should().Be(status, await response.Content.ReadAsStringAsync(Ct));
            if (code is not null)
            {
                (await CodeOf(response)).Should().Be(code);
            }
        }

        await Expect(new { jobId = setup.JobId, database = "crm" }, HttpStatusCode.Conflict, "database_not_backed_up");
        await Expect(new { jobId = Guid.NewGuid(), database = "shop" }, HttpStatusCode.Conflict, "database_not_backed_up");
        await Expect(new { jobId = setup.JobId, database = "shop", targetInstanceId = foreignInstance }, HttpStatusCode.NotFound, "restore_target_not_found");
        await Expect(new { jobId = setup.JobId, database = "shop", targetInstanceId = postgresInstance }, HttpStatusCode.Conflict, "restore_engine_mismatch");
        await Expect(new { jobId = setup.JobId, database = "shop", targetDatabase = "x`; DROP DATABASE shop" }, HttpStatusCode.BadRequest, null);
        await Expect(new { jobId = setup.JobId, database = "shop", snapshot = "--tag=x" }, HttpStatusCode.BadRequest, null);
        (await setup.Admin.PostAsync($"{Url}/{Guid.NewGuid()}/restore", new { jobId = setup.JobId, database = "shop" })).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var (viewer, _) = await SignedInAsync(setup.Factory, Roles.Viewer);
        using var _viewer = viewer;
        (await viewer.PostAsync(restoreUrl, new { jobId = setup.JobId, database = "shop" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var otherTenant = await TestTenants.CreateAsync(setup.Factory, "autre");
        var (stranger, _) = await SignedInAsync(setup.Factory, tenantId: otherTenant);
        using var _stranger = stranger;
        (await stranger.PostAsync(restoreUrl, new { jobId = setup.JobId, database = "shop" })).StatusCode.Should().Be(HttpStatusCode.NotFound);

        await agent.ShouldHaveReceivedNothingAsync("every request was refused by the server");
        (await AuditAsync(setup.Factory, AuditAction.DatabaseRestoreRequested)).Should().HaveCount(6).And.OnlyContain(e => !e.Success);
    }

    [Fact]
    public async Task Cancel_SendsCancelRun_ForARunningRestoreOnly_AndIsAudited()
    {
        await using var setup = await ArrangeAsync(postgres);
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);
        var (request, response) = await RestoreAsync(setup, agent, new { jobId = setup.JobId, database = "shop", targetInstanceId = setup.TargetId });
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var restoreId = request.RestoreDatabase.RestoreId;
        var cancelUrl = $"{Url}/restores/{restoreId}/cancel";

        (await setup.Admin.PostAsync($"{Url}/restores/{Guid.NewGuid()}/cancel")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var (viewer, _) = await SignedInAsync(setup.Factory, Roles.Viewer);
        using var _viewer = viewer;
        (await viewer.PostAsync(cancelUrl)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // The agent no longer runs it (ended meanwhile): 409.
        var gone = setup.Admin.PostAsync(cancelUrl);
        var first = await agent.NextRequestAsync(ServerMessage.PayloadOneofCase.CancelRun);
        first.CancelRun.RunId.Should().Be(restoreId);
        await agent.AnswerAsync(new CommandResponse { CorrelationId = first.CorrelationId, Status = ResponseStatus.ErrorNotFound });
        using (var notRunning = await gone)
        {
            notRunning.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await CodeOf(notRunning)).Should().Be("restore_not_running");
        }

        var cancel = setup.Admin.PostAsync(cancelUrl);
        var second = await agent.NextRequestAsync(ServerMessage.PayloadOneofCase.CancelRun);
        await agent.AnswerAsync(new CommandResponse { CorrelationId = second.CorrelationId, Status = ResponseStatus.Ok, Ack = new Ack() });
        (await cancel).StatusCode.Should().Be(HttpStatusCode.Accepted);

        await agent.SendAsync(new AgentMessage { JobEvent = Event(request, JobEventType.Cancelled) });
        await EventuallyAsync(async () => (await RestoreOf(setup, restoreId)).GetProperty("status").GetString() == "cancelled");

        using (var ended = await setup.Admin.PostAsync(cancelUrl))
        {
            ended.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await CodeOf(ended)).Should().Be("restore_not_running");
        }

        var audit = await AuditAsync(setup.Factory, AuditAction.DatabaseRestoreCancelRequested);
        audit.Select(e => e.Success).Should().Equal(false, true);
        audit[1].GetDetails()["restoreId"].Should().Be(restoreId);
        await agent.ShouldHaveReceivedNothingAsync("an ended restore is not cancelled");
    }
}
