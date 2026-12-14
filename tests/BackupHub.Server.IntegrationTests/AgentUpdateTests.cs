using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using BackupHub.Agent.Enrollment;
using BackupHub.Application.Updates;
using BackupHub.Contracts.V1;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Security;
using BackupHub.Server.IntegrationTests.Infrastructure;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using static BackupHub.Server.IntegrationTests.Infrastructure.JobTestKit;

namespace BackupHub.Server.IntegrationTests;

/// <summary>
/// Phase 10, sub-step 10b-2 (F41, S11): an administrator uploads a signed package, then asks an agent to install it
/// with a TOTP code. <c>UpdateAgent</c> carries no URL and no command; the agent downloads the package with
/// <c>DownloadUpdate</c>, only its own and only while the update waits, and reports with <c>UpdateEvent</c>; its
/// <c>Hello</c> with the new version ends it too. Every change is audited (S7); another tenant sees nothing (S19).
/// </summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class AgentUpdateTests(PostgresFixture postgres)
{
    private const string Url = "/api/v1/agent-updates";
    private const string Packages = Url + "/packages";
    private const string Version = "99.0.0";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The platform the fake agents announce: the machine running the tests.</summary>
    private static string Rid
    {
        get
        {
            var info = AgentInfoFactory.Create();
            return BackupHub.Domain.Updates.AgentUpdatePackage.RidOf(info.Os, info.Arch);
        }
    }

    private sealed record Setup(ServerFactory Factory, ApiClient Admin, TestUser User, EnrolledTestAgent Agent) : IAsyncDisposable
    {
        public string UpdateUrl => $"/api/v1/agents/{Agent.AgentId}/update";

        public string Code => Totp.Code(User.AuthenticatorKey!);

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
        return new Setup(factory, admin, user, agent);
    }

    private static string Signature(string version = Version, string? rid = null, string product = "backuphub-agent") =>
        $"untrusted comment: signature from minisign secret key\nRUQAAAAAAAAAAA==\ntrusted comment: product={product} version={version} rid={rid ?? Rid}\nAAAAAAAAAA==\n";

    private static async Task<HttpResponseMessage> UploadAsync(ApiClient admin, byte[] content, string? signature)
    {
        await admin.FetchXsrfTokenAsync();
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(Packages, UriKind.Relative)) { Content = new ByteArrayContent(content) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        if (signature is not null)
        {
            request.Headers.Add("X-Package-Signature", Convert.ToBase64String(Encoding.UTF8.GetBytes(signature)));
        }

        return await admin.Http.SendAsync(request, Ct);
    }

    private static async Task<Guid> PackageAsync(Setup setup, byte[] content, string version = Version, string? rid = null)
    {
        using var response = await UploadAsync(setup.Admin, content, Signature(version, rid));
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await JsonOf(response)).GetProperty("id").GetGuid();
    }

    /// <summary>Posts the update, answers it as the agent would, and returns the request it received with the HTTP answer.</summary>
    private static async Task<(ServerMessage Request, HttpResponseMessage Response)> UpdateAsync(
        Setup setup, FakeAgent agent, Guid packageId, ResponseStatus status = ResponseStatus.Ok)
    {
        var call = setup.Admin.PostAsync(setup.UpdateUrl, new { packageId, code = setup.Code });
        var next = agent.NextRequestAsync(ServerMessage.PayloadOneofCase.UpdateAgent);
        if (await Task.WhenAny(call, next) == call)
        {
            var early = await call;
            early.StatusCode.Should().Be(HttpStatusCode.Accepted, await early.Content.ReadAsStringAsync(Ct));
        }

        var request = await next;
        var answer = new CommandResponse { CorrelationId = request.CorrelationId, Status = status };
        if (status == ResponseStatus.Ok)
        {
            answer.Ack = new Ack();
        }

        await agent.AnswerAsync(answer);
        return (request, await call);
    }

    private static async Task<byte[]> DownloadAsync(FakeAgent agent, string updateId, List<int>? chunkSizes = null)
    {
        using var call = agent.Gateway.DownloadUpdate(new DownloadUpdateRequest { UpdateId = updateId }, cancellationToken: Ct);
        using var buffer = new MemoryStream();
        while (await call.ResponseStream.MoveNext(Ct))
        {
            var data = call.ResponseStream.Current.Data;
            chunkSizes?.Add(data.Length);
            data.WriteTo(buffer);
        }

        return buffer.ToArray();
    }

    private static UpdateEvent Event(string updateId, UpdateState state, string reason = "") => new()
    {
        UpdateId = updateId,
        State = state,
        Version = "0.4.0",
        Reason = reason,
        TimestampUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
    };

    private static async Task<string?> StatusOf(Setup setup, string updateId) =>
        (await JsonOf(await setup.Admin.GetAsync($"{Url}/{updateId}"))).GetProperty("status").GetString();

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
    public async Task Upload_ThenUpdate_TheAgentDownloadsItsOwnPackage_AndItsHelloWithTheNewVersionEndsIt()
    {
        await using var setup = await ArrangeAsync(postgres);
        var content = RandomNumberGenerator.GetBytes((5 * 1024 * 1024 / 2) + 17);

        using (var uploaded = await UploadAsync(setup.Admin, content, Signature()))
        {
            uploaded.StatusCode.Should().Be(HttpStatusCode.Created, await uploaded.Content.ReadAsStringAsync(Ct));
            var package = await JsonOf(uploaded);
            package.GetProperty("version").GetString().Should().Be(Version);
            package.GetProperty("rid").GetString().Should().Be(Rid);
            package.GetProperty("sizeBytes").GetInt64().Should().Be(content.Length);
            package.GetProperty("sha256").GetString().Should().Be(Convert.ToHexStringLower(SHA256.HashData(content)));
        }

        using (var duplicate = await UploadAsync(setup.Admin, content, Signature()))
        {
            duplicate.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await CodeOf(duplicate)).Should().Be("package_exists");
        }

        var listed = await JsonOf(await setup.Admin.GetAsync(Packages));
        listed.GetArrayLength().Should().Be(1);
        var packageId = listed[0].GetProperty("id").GetGuid();

        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent, agentVersion: "0.4.0");
        using (var noCode = await setup.Admin.PostAsync(setup.UpdateUrl, new { packageId }))
        {
            noCode.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        using (var wrong = await setup.Admin.PostAsync(setup.UpdateUrl, new { packageId, code = Totp.WrongCode(setup.User.AuthenticatorKey!) }))
        {
            wrong.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await CodeOf(wrong)).Should().Be("invalid_code");
        }

        var (request, response) = await UpdateAsync(setup, agent, packageId);

        response.StatusCode.Should().Be(HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync(Ct));
        var update = request.UpdateAgent;
        update.Version.Should().Be(Version);
        update.SizeBytes.Should().Be((ulong)content.Length);
        update.Sha256.Should().Be(Convert.ToHexStringLower(SHA256.HashData(content)));
        update.Signature.Should().Be(Signature());
        var accepted = await JsonOf(response);
        accepted.GetProperty("id").GetString().Should().Be(update.UpdateId);
        accepted.GetProperty("status").GetString().Should().Be("pending");
        accepted.GetProperty("fromVersion").GetString().Should().Be("0.4.0");

        // Another agent of the tenant gets nothing; the agent gets its package, in chunks of 1 MiB at most.
        using var neighbour = await AgentAsync(setup.Factory, hostname: "voisin");
        await using (var stranger = await FakeAgent.ConnectAsync(setup.Factory, neighbour))
        {
            var foreign = () => DownloadAsync(stranger, update.UpdateId);
            (await foreign.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.PermissionDenied);
            await stranger.SendAsync(new AgentMessage { UpdateEvent = Event(update.UpdateId, UpdateState.Failed, "download_failed") });
        }

        var chunks = new List<int>();
        (await DownloadAsync(agent, update.UpdateId, chunks)).Should().Equal(content);
        chunks.Should().Equal(1024 * 1024, 1024 * 1024, content.Length - (2 * 1024 * 1024));

        await agent.SendAsync(new AgentMessage { UpdateEvent = Event(update.UpdateId, UpdateState.Downloading) });
        await agent.SendAsync(new AgentMessage { UpdateEvent = Event(update.UpdateId, UpdateState.Installing) });
        await EventuallyAsync(async () => await StatusOf(setup, update.UpdateId) == "installing");

        // Installing: no more download, and the package stays.
        var late = () => DownloadAsync(agent, update.UpdateId);
        (await late.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.PermissionDenied);
        using (var inUse = await setup.Admin.SendAsync(HttpMethod.Delete, $"{Packages}/{packageId}"))
        {
            inUse.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await CodeOf(inUse)).Should().Be("package_in_use");
        }

        // The new version says hello: the update worked.
        await using (await FakeAgent.ConnectAsync(setup.Factory, setup.Agent, agentVersion: Version))
        {
            await EventuallyAsync(async () => await StatusOf(setup, update.UpdateId) == "succeeded");
        }

        var history = await JsonOf(await setup.Admin.GetAsync($"{Url}?agentId={setup.Agent.AgentId}"));
        history.GetArrayLength().Should().Be(1);
        history[0].GetProperty("toVersion").GetString().Should().Be(Version);
        history[0].GetProperty("finishedAt").ValueKind.Should().NotBe(System.Text.Json.JsonValueKind.Null);

        using (var deleted = await setup.Admin.SendAsync(HttpMethod.Delete, $"{Packages}/{packageId}"))
        {
            deleted.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        (await JsonOf(await setup.Admin.GetAsync(Packages))).GetArrayLength().Should().Be(0);
        Directory.EnumerateFiles(setup.Factory.DataDirectory, "*", SearchOption.AllDirectories)
            .Where(f => f.Contains($"{Path.DirectorySeparatorChar}updates{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Should().BeEmpty();

        var uploads = await AuditAsync(setup.Factory, AuditAction.AgentUpdatePackageUploaded);
        uploads.Select(e => (e.Success, e.GetDetails().GetValueOrDefault("reason"))).Should().Equal((true, null), (false, "package_exists"));
        var requested = await AuditAsync(setup.Factory, AuditAction.AgentUpdateRequested);
        requested.Select(e => (e.Success, e.GetDetails().GetValueOrDefault("reason"))).Should().Equal((false, "invalid_code"), (true, null));
        requested.Should().NotContain(e => e.Details != null && e.Details.Contains(setup.Code, StringComparison.Ordinal));
        var finished = (await AuditAsync(setup.Factory, AuditAction.AgentUpdateFinished)).Should().ContainSingle().Subject;
        finished.Success.Should().BeTrue();
        finished.AgentId.Should().Be(setup.Agent.AgentId);
        finished.GetDetails()["status"].Should().Be("Succeeded");
        (await AuditAsync(setup.Factory, AuditAction.AgentUpdatePackageDeleted)).Select(e => e.Success).Should().Equal(false, true);
    }

    [Fact]
    public async Task TheAgentsEvents_EndTheUpdate_OnceOnly_AndUnreadableOnesKeepTheStreamOpen()
    {
        await using var setup = await ArrangeAsync(postgres);
        var packageId = await PackageAsync(setup, [0x7F, 0x45, 0x4C, 0x46, 1, 2, 3]);
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent, agentVersion: "0.4.0");
        var (request, response) = await UpdateAsync(setup, agent, packageId);
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var updateId = request.UpdateAgent.UpdateId;

        await agent.SendAsync(new AgentMessage { UpdateEvent = Event("not-a-guid", UpdateState.Installing) });
        await agent.SendAsync(new AgentMessage { UpdateEvent = Event(updateId, UpdateState.Installing, "Not A Code; rm -rf") });
        await agent.SendAsync(new AgentMessage { UpdateEvent = Event(updateId, UpdateState.Unspecified) });
        await agent.SendAsync(new AgentMessage { UpdateEvent = Event(updateId, UpdateState.Installing) });
        await EventuallyAsync(async () => await StatusOf(setup, updateId) == "installing");
        await agent.SendAsync(new AgentMessage { UpdateEvent = Event(updateId, UpdateState.RolledBack, "no_reconnection") });
        await EventuallyAsync(async () => await StatusOf(setup, updateId) == "rolledBack");
        // A late event changes nothing.
        await agent.SendAsync(new AgentMessage { UpdateEvent = Event(updateId, UpdateState.Committed) });
        await agent.SendAsync(new AgentMessage { Heartbeat = new Heartbeat { TimestampUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() } });

        var update = await JsonOf(await setup.Admin.GetAsync($"{Url}/{updateId}"));
        update.GetProperty("status").GetString().Should().Be("rolledBack");
        update.GetProperty("reason").GetString().Should().Be("no_reconnection");
        var finished = (await AuditAsync(setup.Factory, AuditAction.AgentUpdateFinished)).Should().ContainSingle().Subject;
        finished.Success.Should().BeFalse();
        finished.GetDetails()["reason"].Should().Be("no_reconnection");

        // Another update may follow.
        var (_, again) = await UpdateAsync(setup, agent, packageId);
        again.StatusCode.Should().Be(HttpStatusCode.Accepted);
    }

    [Fact]
    public async Task Refusals_ComeBeforeTheAgent_OrFailTheUpdate()
    {
        await using var setup = await ArrangeAsync(postgres);
        var content = new byte[] { 0x7F, 0x45, 0x4C, 0x46, 9 };

        using (var unsigned = await UploadAsync(setup.Admin, content, null))
        {
            unsigned.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await CodeOf(unsigned)).Should().Be("invalid_signature");
        }

        using (var unknownPlatform = await UploadAsync(setup.Admin, content, Signature(rid: "freebsd-x64")))
        {
            (await CodeOf(unknownPlatform)).Should().Be("invalid_signature");
        }

        using (var empty = await UploadAsync(setup.Admin, [], Signature()))
        {
            empty.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await CodeOf(empty)).Should().Be("invalid_size");
        }

        var otherPlatform = await PackageAsync(setup, content, rid: Rid == "win-x64" ? "linux-x64" : "win-x64");
        var packageId = await PackageAsync(setup, content);

        using (var wrongPlatform = await setup.Admin.PostAsync(setup.UpdateUrl, new { packageId = otherPlatform, code = setup.Code }))
        {
            wrongPlatform.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await CodeOf(wrongPlatform)).Should().Be("package_wrong_platform");
        }

        using (var unknown = await setup.Admin.PostAsync(setup.UpdateUrl, new { packageId = Guid.NewGuid(), code = setup.Code }))
        {
            unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await CodeOf(unknown)).Should().Be("package_not_found");
        }

        using (var noAgent = await setup.Admin.PostAsync($"/api/v1/agents/{Guid.NewGuid()}/update", new { packageId, code = setup.Code }))
        {
            noAgent.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        // Offline: recorded, then failed at once.
        using (var offline = await setup.Admin.PostAsync(setup.UpdateUrl, new { packageId, code = setup.Code }))
        {
            offline.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await CodeOf(offline)).Should().Be("agent_offline");
        }

        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);
        var (_, disabled) = await UpdateAsync(setup, agent, packageId, ResponseStatus.ErrorDisabled);
        disabled.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await CodeOf(disabled)).Should().Be("update_disabled");
        var (_, busy) = await UpdateAsync(setup, agent, packageId, ResponseStatus.ErrorBusy);
        (await CodeOf(busy)).Should().Be("run_in_progress");

        var (_, accepted) = await UpdateAsync(setup, agent, packageId);
        accepted.StatusCode.Should().Be(HttpStatusCode.Accepted);
        using (var inProgress = await setup.Admin.PostAsync(setup.UpdateUrl, new { packageId, code = setup.Code }))
        {
            inProgress.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await CodeOf(inProgress)).Should().Be("update_in_progress");
        }

        var history = await JsonOf(await setup.Admin.GetAsync($"{Url}?agentId={setup.Agent.AgentId}"));
        history.EnumerateArray().Select(u => (u.GetProperty("status").GetString(), u.GetProperty("reason").GetString()))
            .Should().Equal(("pending", null), ("failed", "run_in_progress"), ("failed", "update_disabled"), ("failed", "agent_offline"));
        var requested = await AuditAsync(setup.Factory, AuditAction.AgentUpdateRequested);
        requested.Select(e => e.GetDetails().GetValueOrDefault("reason")).Should().Equal(
            "package_wrong_platform", "package_not_found", "agent_offline", "update_disabled", "run_in_progress", null, "update_in_progress");
    }

    [Fact]
    public async Task ASilentUpdate_Expires_AndAnotherTenantSeesNothing()
    {
        await using var setup = await ArrangeAsync(postgres);
        var packageId = await PackageAsync(setup, [0x7F, 0x45, 0x4C, 0x46, 4]);
        await using var agent = await FakeAgent.ConnectAsync(setup.Factory, setup.Agent);
        var (request, _) = await UpdateAsync(setup, agent, packageId);
        var updateId = request.UpdateAgent.UpdateId;

        var other = await TestTenants.CreateAsync(setup.Factory, "other");
        var (otherAdmin, _) = await SignedInAsync(setup.Factory, Roles.Admin, other);
        using (otherAdmin)
        {
            (await otherAdmin.GetAsync($"{Url}/{updateId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await JsonOf(await otherAdmin.GetAsync(Packages))).GetArrayLength().Should().Be(0);
            (await JsonOf(await otherAdmin.GetAsync(Url))).GetArrayLength().Should().Be(0);
            using var foreign = await otherAdmin.SendAsync(HttpMethod.Delete, $"{Packages}/{packageId}");
            foreign.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        await using (var scope = TestTenants.Scope(setup.Factory, other))
        {
            (await scope.ServiceProvider.GetRequiredService<IAgentUpdates>().ExpireAsync(DateTimeOffset.UtcNow.AddMinutes(1), Ct)).Should().Be(0);
        }

        await using (var scope = TestTenants.Scope(setup.Factory))
        {
            (await scope.ServiceProvider.GetRequiredService<IAgentUpdates>().ExpireAsync(DateTimeOffset.UtcNow.AddMinutes(1), Ct)).Should().Be(1);
        }

        var expired = await JsonOf(await setup.Admin.GetAsync($"{Url}/{updateId}"));
        expired.GetProperty("status").GetString().Should().Be("failed");
        expired.GetProperty("reason").GetString().Should().Be("timed_out");
    }
}
