using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BackupHub.Application.Agents;
using BackupHub.Contracts;
using BackupHub.Contracts.V1;
using BackupHub.Domain.Agents;
using BackupHub.Infrastructure.Persistence;
using BackupHub.Server.Agents;
using BackupHub.Server.IntegrationTests.Infrastructure;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BackupHub.Server.IntegrationTests;

/// <summary>
/// Phase 02, sub-step 02b-1a: <c>AgentGateway</c> over mTLS (chain to the internal CA, revocation in the database,
/// identity from the certificate), <c>Connect</c> with <c>Hello</c>, <c>Welcome</c> and heartbeats, one stream per
/// agent, tenant of the agent (SECURITY.md S3, S19).
/// </summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class AgentGatewayTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Hello NewHello(uint version = AgentProtocol.Version, string hostname = "vps-01", string root = "/srv") => new()
    {
        ProtocolVersion = version,
        Info = new AgentInfo
        {
            Hostname = hostname,
            Os = "linux",
            OsVersion = "Debian 13",
            Arch = "x64",
            AgentVersion = "0.2.1",
            ResticVersion = "0.18.0",
            RcloneVersion = "1.71.0",
        },
        AllowedRoots = { root, "/home" },
        AvailableHooks = { "stop-db" },
        // No job: already in sync, the server sends no SyncSchedule on these raw streams.
        ScheduleRevision = FakeAgent.NoJobsScheduleRevision,
    };

    private static AgentMessage Message(Hello hello) => new() { Hello = hello };

    private static AgentMessage Message(Heartbeat heartbeat) => new() { Heartbeat = heartbeat };

    /// <summary>Opens a stream, sends <c>Hello</c> and reads the <c>Welcome</c>.</summary>
    private static async Task<(AsyncDuplexStreamingCall<AgentMessage, ServerMessage> Call, Welcome Welcome)> OpenAsync(AgentChannelClient client, Hello? hello = null)
    {
        var call = client.Gateway.Connect(cancellationToken: Ct);
        await call.RequestStream.WriteAsync(Message(hello ?? NewHello()), Ct);
        (await call.ResponseStream.MoveNext(Ct)).Should().BeTrue();
        call.ResponseStream.Current.PayloadCase.Should().Be(ServerMessage.PayloadOneofCase.Welcome);
        return (call, call.ResponseStream.Current.Welcome);
    }

    /// <summary>Sends the messages and returns the error that ends the stream.</summary>
    private static async Task<RpcException> RefusedAsync(AgentChannelClient client, params AgentMessage[] messages)
    {
        using var call = client.Gateway.Connect(cancellationToken: Ct);
        try
        {
            foreach (var message in messages)
            {
                await call.RequestStream.WriteAsync(message, Ct);
            }

            await call.RequestStream.CompleteAsync();
        }
        catch (Exception e) when (e is RpcException or InvalidOperationException)
        {
            // The server may end the call before every message is written: the status is read below.
        }

        var read = async () =>
        {
            while (await call.ResponseStream.MoveNext(Ct))
            {
            }
        };
        return (await read.Should().ThrowAsync<RpcException>()).Which;
    }

    private static async Task<T> InTenantAsync<T>(ServerFactory factory, Func<BackupHubDbContext, Task<T>> query, Guid? tenantId = null)
    {
        await using var scope = TestTenants.Scope(factory, tenantId);
        return await query(scope.ServiceProvider.GetRequiredService<BackupHubDbContext>());
    }

    private static Task<Domain.Agents.Agent> AgentAsync(ServerFactory factory, Guid agentId, Guid? tenantId = null) =>
        InTenantAsync(factory, db => db.Agents.AsNoTracking().SingleAsync(a => a.Id == agentId, Ct), tenantId);

    private static async Task EventuallyAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!await condition())
        {
            DateTime.UtcNow.Should().BeBefore(deadline, "the condition should be met within 10 s");
            await Task.Delay(50, Ct);
        }
    }

    private static async Task<ServerFactory> StartAsync(PostgresFixture postgres)
    {
        var factory = await ServerFactory.CreateAsync(postgres);
        factory.StartKestrel();
        return factory;
    }

    [Fact]
    public async Task AStreamClosedWhileItsScheduleIsSent_EndsWithoutError()
    {
        // 05a-2: a Hello without revision makes the server send SyncSchedule while the agent may already be leaving.
        await using var factory = await StartAsync(postgres);
        using var agent = await EnrolledTestAgent.EnrollAsync(factory);
        using var client = agent.Connect(factory);

        for (var i = 0; i < 20; i++)
        {
            var hello = NewHello();
            hello.ScheduleRevision = string.Empty;
            var (call, _) = await OpenAsync(client, hello);
            using (call)
            {
                await call.RequestStream.CompleteAsync();
                var read = async () =>
                {
                    while (await call.ResponseStream.MoveNext(Ct))
                    {
                        call.ResponseStream.Current.PayloadCase.Should().Be(ServerMessage.PayloadOneofCase.SyncSchedule);
                    }
                };

                await read.Should().NotThrowAsync("closing the stream is the agent's right, at any time");
                call.GetStatus().StatusCode.Should().Be(StatusCode.OK);
            }

            await EventuallyAsync(() => Task.FromResult(!factory.Services.GetRequiredService<IConnectedAgents>().IsConnected(agent.AgentId)));
        }
    }

    [Fact]
    public async Task Connect_Hello_IsAnsweredByWelcomeAndUpdatesTheAgent()
    {
        await using var factory = await StartAsync(postgres);
        using var agent = await EnrolledTestAgent.EnrollAsync(factory);
        using var client = agent.Connect(factory);
        var before = DateTimeOffset.UtcNow;

        var (call, welcome) = await OpenAsync(client, NewHello(hostname: "vps-01.example.org"));

        welcome.AgentId.Should().Be(agent.AgentId.ToString());
        welcome.ProtocolVersion.Should().Be(AgentProtocol.Version);
        welcome.HeartbeatIntervalSeconds.Should().Be(30);
        DateTimeOffset.FromUnixTimeMilliseconds(welcome.ServerTimeUnixMs).Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));
        factory.Services.GetRequiredService<IConnectedAgents>().IsConnected(agent.AgentId).Should().BeTrue();
        var stored = await AgentAsync(factory, agent.AgentId);
        stored.Hostname.Should().Be("vps-01.example.org");
        stored.Name.Should().Be("vps-01", "renaming is the user's choice, not the agent's");
        stored.AgentVersion.Should().Be("0.2.1");
        stored.ResticVersion.Should().Be("0.18.0");
        stored.RcloneVersion.Should().Be("1.71.0");
        stored.AllowedRoots.Should().Equal("/srv", "/home");
        stored.AvailableHooks.Should().Equal("stop-db");
        stored.LastSeenAt.Should().NotBeNull().And.BeOnOrAfter(before.AddSeconds(-1));

        await call.RequestStream.CompleteAsync();
        (await call.ResponseStream.MoveNext(Ct)).Should().BeFalse();
        call.Dispose();
        await EventuallyAsync(() => Task.FromResult(!factory.Services.GetRequiredService<IConnectedAgents>().IsConnected(agent.AgentId)));
    }

    [Fact]
    public async Task Connect_WithoutCertificate_IsUnauthenticated()
    {
        await using var factory = await StartAsync(postgres);
        using var agent = await EnrolledTestAgent.EnrollAsync(factory);
        using var client = AgentChannelClient.Create("127.0.0.1", factory.AgentsPort, agent.CaFingerprint);

        var refusal = await RefusedAsync(client, Message(NewHello()));

        refusal.StatusCode.Should().Be(StatusCode.Unauthenticated);
        (await AgentAsync(factory, agent.AgentId)).LastSeenAt.Should().BeNull();
    }

    /// <summary>
    /// 10c-3 (S3): <c>Enroll</c> is the only RPC served without a client certificate. Every method of every other gRPC
    /// service carries the certificate policy, and each RPC of the gateway refuses a channel without one.
    /// </summary>
    [Fact]
    public async Task EveryRpcButEnroll_RequiresTheAgentCertificate()
    {
        await using var factory = await StartAsync(postgres);
        using var agent = await EnrolledTestAgent.EnrollAsync(factory);

        var methods = factory.Services.GetRequiredService<Microsoft.AspNetCore.Routing.EndpointDataSource>().Endpoints
            .Select(e => (Endpoint: e, Grpc: e.Metadata.GetMetadata<Grpc.AspNetCore.Server.GrpcMethodMetadata>()))
            .Where(e => e.Grpc is not null && e.Grpc.Method.Name != "*")
            .ToList();
        var anonymous = methods
            .Where(e => e.Endpoint.Metadata.GetMetadata<Microsoft.AspNetCore.Authorization.IAllowAnonymous>() is not null)
            .Select(e => e.Grpc!.Method.FullName);
        anonymous.Should().Equal("/backuphub.v1.Enrollment/Enroll");
        var gateway = methods.Where(e => e.Grpc!.Method.ServiceName == "backuphub.v1.AgentGateway").ToList();
        gateway.Select(e => e.Grpc!.Method.Name).Should().BeEquivalentTo(
            "Connect", "RenewCertificate", "GetDestinationSecrets", "GetJobSecrets", "GetRestoreSecrets", "DownloadUpdate");
        foreach (var (endpoint, grpc) in methods.Where(e => e.Grpc!.Method.ServiceName != "backuphub.v1.Enrollment"))
        {
            endpoint.Metadata.GetOrderedMetadata<Microsoft.AspNetCore.Authorization.IAuthorizeData>()
                .Select(a => a.Policy).Should().Contain(AgentCertificateAuthentication.Policy, grpc!.Method.FullName);
        }

        using var client = AgentChannelClient.Create("127.0.0.1", factory.AgentsPort, agent.CaFingerprint);
        var refusals = new List<Func<Task>>
        {
            async () => await client.Gateway.RenewCertificateAsync(new RenewCertificateRequest(), cancellationToken: Ct),
            async () => await client.Gateway.GetDestinationSecretsAsync(new GetDestinationSecretsRequest(), cancellationToken: Ct),
            async () => await client.Gateway.GetJobSecretsAsync(new GetJobSecretsRequest(), cancellationToken: Ct),
            async () => await client.Gateway.GetRestoreSecretsAsync(new GetRestoreSecretsRequest(), cancellationToken: Ct),
            async () =>
            {
                using var download = client.Gateway.DownloadUpdate(new DownloadUpdateRequest(), cancellationToken: Ct);
                await download.ResponseStream.MoveNext(Ct);
            },
        };
        foreach (var call in refusals)
        {
            (await call.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.Unauthenticated);
        }

        (await RefusedAsync(client, Message(NewHello()))).StatusCode.Should().Be(StatusCode.Unauthenticated);
    }

    /// <summary>10c-3 (S3): the agents port speaks TLS 1.2 at least.</summary>
    [Fact]
    public async Task AgentsPort_RefusesTlsBelow12()
    {
        await using var factory = await StartAsync(postgres);

        (await HandshakeAsync(factory.AgentsPort, System.Security.Authentication.SslProtocols.Tls12)).Should().BeTrue();
#pragma warning disable SYSLIB0039, CA5397 // TLS 1.1 on purpose: it must be refused.
        (await HandshakeAsync(factory.AgentsPort, System.Security.Authentication.SslProtocols.Tls11)).Should().BeFalse();
#pragma warning restore SYSLIB0039, CA5397
    }

    private static async Task<bool> HandshakeAsync(int port, System.Security.Authentication.SslProtocols protocol)
    {
        using var tcp = new System.Net.Sockets.TcpClient();
        await tcp.ConnectAsync(System.Net.IPAddress.Loopback, port, Ct);
        // Only the protocol version is under test here; the agents pin the CA themselves (S3).
#pragma warning disable CA5359
        await using var tls = new System.Net.Security.SslStream(tcp.GetStream(), leaveInnerStreamOpen: false, (_, _, _, _) => true);
#pragma warning restore CA5359
        try
        {
            await tls.AuthenticateAsClientAsync(new System.Net.Security.SslClientAuthenticationOptions
            {
                TargetHost = "127.0.0.1",
                EnabledSslProtocols = protocol,
                ApplicationProtocols = [System.Net.Security.SslApplicationProtocol.Http2],
            }, Ct);
            return tls.SslProtocol >= System.Security.Authentication.SslProtocols.Tls12;
        }
        catch (Exception e) when (e is System.Security.Authentication.AuthenticationException or IOException)
        {
            return false;
        }
    }

    [Fact]
    public async Task Connect_CertificateOfAnotherCa_IsUnauthenticated()
    {
        await using var factory = await StartAsync(postgres);
        using var agent = await EnrolledTestAgent.EnrollAsync(factory);
        // Same subject as the real agent, signed by an impostor CA: only the signature chain counts.
        using var caKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var caRequest = new CertificateRequest("CN=Agent CA impostor", caKey, HashAlgorithmName.SHA256);
        caRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        caRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        using var ca = caRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddYears(1));
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={agent.AgentId:D}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.2")], false));
        using var forged = request.Create(ca, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(30), RandomNumberGenerator.GetBytes(16));
        using var certificate = EnrolledTestAgent.WithKey(forged.RawData, key);
        using var client = agent.Connect(factory, certificate);

        var refusal = await RefusedAsync(client, Message(NewHello()));

        refusal.StatusCode.Should().Be(StatusCode.Unauthenticated);
        (await AgentAsync(factory, agent.AgentId)).LastSeenAt.Should().BeNull();
    }

    [Fact]
    public async Task Connect_CertificateOfTheCaUnknownInTheDatabase_IsUnauthenticated()
    {
        await using var factory = await StartAsync(postgres);
        using var agent = await EnrolledTestAgent.EnrollAsync(factory);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var issued = factory.Services.GetRequiredService<ICertificateAuthority>().IssueAgentCertificate(
            new CertificateRequest("CN=agent", key, HashAlgorithmName.SHA256).CreateSigningRequest(), agent.AgentId);
        using var certificate = EnrolledTestAgent.WithKey(issued.Der, key);
        using var client = agent.Connect(factory, certificate);

        var refusal = await RefusedAsync(client, Message(NewHello()));

        refusal.StatusCode.Should().Be(StatusCode.Unauthenticated);
    }

    [Fact]
    public async Task Connect_CertificateNamingAnotherAgent_IsUnauthenticated()
    {
        await using var factory = await StartAsync(postgres);
        using var agent = await EnrolledTestAgent.EnrollAsync(factory);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var issued = factory.Services.GetRequiredService<ICertificateAuthority>().IssueAgentCertificate(
            new CertificateRequest("CN=agent", key, HashAlgorithmName.SHA256).CreateSigningRequest(), Guid.NewGuid());
        // Recorded for the enrolled agent although its CN names another one.
        await InTenantAsync(factory, db =>
        {
            db.AgentCertificates.Add(AgentCertificate.Create(Guid.NewGuid(), agent.AgentId, issued.Thumbprint, issued.SerialNumber, issued.NotBefore, issued.NotAfter));
            return db.SaveChangesAsync(Ct);
        });
        using var certificate = EnrolledTestAgent.WithKey(issued.Der, key);
        using var client = agent.Connect(factory, certificate);

        var refusal = await RefusedAsync(client, Message(NewHello()));

        refusal.StatusCode.Should().Be(StatusCode.Unauthenticated);
    }

    [Fact]
    public async Task Connect_RevokedCertificate_IsUnauthenticated()
    {
        await using var factory = await StartAsync(postgres);
        using var agent = await EnrolledTestAgent.EnrollAsync(factory);
        await InTenantAsync(factory, db => db.AgentCertificates
            .Where(c => c.AgentId == agent.AgentId)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.RevokedAt, DateTimeOffset.UtcNow), Ct));
        using var client = agent.Connect(factory);

        var refusal = await RefusedAsync(client, Message(NewHello()));

        refusal.StatusCode.Should().Be(StatusCode.Unauthenticated);
        (await AgentAsync(factory, agent.AgentId)).LastSeenAt.Should().BeNull();
    }

    [Fact]
    public async Task Connect_RevokedAgent_IsUnauthenticated()
    {
        await using var factory = await StartAsync(postgres);
        using var agent = await EnrolledTestAgent.EnrollAsync(factory);
        await InTenantAsync(factory, db => db.Agents
            .Where(a => a.Id == agent.AgentId)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.Status, AgentStatus.Revoked), Ct));
        using var client = agent.Connect(factory);

        var refusal = await RefusedAsync(client, Message(NewHello()));

        refusal.StatusCode.Should().Be(StatusCode.Unauthenticated);
    }

    [Fact]
    public async Task Connect_FirstMessageNotHello_IsInvalidArgument()
    {
        await using var factory = await StartAsync(postgres);
        using var agent = await EnrolledTestAgent.EnrollAsync(factory);
        using var client = agent.Connect(factory);

        var refusal = await RefusedAsync(client, Message(new Heartbeat { TimestampUnixMs = 1 }), Message(NewHello()));

        refusal.StatusCode.Should().Be(StatusCode.InvalidArgument);
        (await AgentAsync(factory, agent.AgentId)).LastSeenAt.Should().BeNull();
        factory.Services.GetRequiredService<IConnectedAgents>().IsConnected(agent.AgentId).Should().BeFalse();
    }

    [Fact]
    public async Task Connect_IncompatibleProtocolVersion_IsFailedPreconditionWithAnExplicitMessage()
    {
        await using var factory = await StartAsync(postgres);
        using var agent = await EnrolledTestAgent.EnrollAsync(factory);
        using var client = agent.Connect(factory);

        var refusal = await RefusedAsync(client, Message(NewHello(version: AgentProtocol.Version + 1)));

        refusal.StatusCode.Should().Be(StatusCode.FailedPrecondition);
        refusal.Status.Detail.Should().Contain($"version {AgentProtocol.Version}");
        (await AgentAsync(factory, agent.AgentId)).LastSeenAt.Should().BeNull();
    }

    [Theory]
    [InlineData("", "/srv")]
    [InlineData("vps-01", "/srv\n/etc")]
    public async Task Connect_InvalidHello_IsInvalidArgument(string hostname, string root)
    {
        await using var factory = await StartAsync(postgres);
        using var agent = await EnrolledTestAgent.EnrollAsync(factory);
        using var client = agent.Connect(factory);

        var refusal = await RefusedAsync(client, Message(NewHello(hostname: hostname, root: root)));

        refusal.StatusCode.Should().Be(StatusCode.InvalidArgument);
        (await AgentAsync(factory, agent.AgentId)).Hostname.Should().Be("vps-01");
    }

    [Fact]
    public async Task Connect_Heartbeat_UpdatesLastSeenAt()
    {
        await using var factory = await StartAsync(postgres);
        using var agent = await EnrolledTestAgent.EnrollAsync(factory);
        using var client = agent.Connect(factory);
        var (call, _) = await OpenAsync(client);
        using var _ = call;
        var old = DateTimeOffset.UtcNow.AddHours(-1);
        await InTenantAsync(factory, db => db.Agents
            .Where(a => a.Id == agent.AgentId)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.LastSeenAt, old), Ct));

        await call.RequestStream.WriteAsync(
            Message(new Heartbeat
            {
                TimestampUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Disks = { new Contracts.V1.DiskUsage { MountPoint = "/", TotalBytes = 100, FreeBytes = 40 } },
            }),
            Ct);

        await EventuallyAsync(async () => (await AgentAsync(factory, agent.AgentId)).LastSeenAt > old.AddMinutes(30));
    }

    public static TheoryData<Heartbeat> InvalidHeartbeats => new()
    {
        new Heartbeat { Disks = { new Contracts.V1.DiskUsage { MountPoint = "/", TotalBytes = 10, FreeBytes = 11 } } },
        new Heartbeat { Disks = { new Contracts.V1.DiskUsage { MountPoint = string.Empty, TotalBytes = 10, FreeBytes = 1 } } },
        new Heartbeat { Disks = { Enumerable.Range(0, Domain.Agents.DiskUsage.MaxPerHeartbeat + 1).Select(i => new Contracts.V1.DiskUsage { MountPoint = $"/d{i}", TotalBytes = 1 }) } },
        new Heartbeat { RunningRunId = "not-a-run-id" },
    };

    [Theory]
    [MemberData(nameof(InvalidHeartbeats))]
    public async Task Connect_InvalidHeartbeat_IsInvalidArgument(Heartbeat heartbeat)
    {
        await using var factory = await StartAsync(postgres);
        using var agent = await EnrolledTestAgent.EnrollAsync(factory);
        using var client = agent.Connect(factory);

        var refusal = await RefusedAsync(client, Message(NewHello()), Message(heartbeat));

        refusal.StatusCode.Should().Be(StatusCode.InvalidArgument);
    }

    /// <summary>
    /// 04c-2: job events are accepted on the stream and logged (stored in 04d); an unreadable one is ignored, never
    /// fatal; a heartbeat names the run in progress.
    /// </summary>
    [Fact]
    public async Task Connect_JobEvents_AreLogged_AndNeverCloseTheStream()
    {
        await using var factory = await StartAsync(postgres);
        using var agent = await EnrolledTestAgent.EnrollAsync(factory);
        using var client = agent.Connect(factory);
        var (call, _) = await OpenAsync(client);
        using var _ = call;
        var runId = Guid.CreateVersion7();
        var jobId = Guid.CreateVersion7();
        JobEvent Event(JobEventType type) => new()
        {
            RunId = runId.ToString("D"),
            JobId = jobId.ToString("D"),
            Type = type,
            Trigger = RunTrigger.Manual,
            TimestampUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
        var failed = Event(JobEventType.Failed);
        failed.ErrorMessage = "restic: secret-looking detail";
        var old = DateTimeOffset.UtcNow.AddHours(-1);
        await InTenantAsync(factory, db => db.Agents
            .Where(a => a.Id == agent.AgentId)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.LastSeenAt, old), Ct));

        AgentMessage[] messages =
        [
            new() { JobEvent = Event(JobEventType.Started) },
            new() { JobEvent = Event(JobEventType.Progress) },
            new() { JobEvent = new JobEvent { RunId = "not-a-run", JobId = jobId.ToString("D"), Type = JobEventType.Started, Trigger = RunTrigger.Manual } },
            new() { JobEvent = Event(JobEventType.Unspecified) },
            new() { JobEvent = Event((JobEventType)42) },
            new() { JobEvent = new JobEvent(Event(JobEventType.Started)) { Trigger = RunTrigger.Unspecified } },
            new() { JobEvent = failed },
            Message(new Heartbeat { TimestampUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), RunningRunId = runId.ToString("D") }),
        ];
        foreach (var message in messages)
        {
            await call.RequestStream.WriteAsync(message, Ct);
        }

        // The heartbeat after the events went through: the stream is still open.
        await EventuallyAsync(async () => (await AgentAsync(factory, agent.AgentId)).LastSeenAt > old.AddMinutes(30));
        // The valid events are logged in Information, below what the test sink keeps: only the refusals show here.
        var logs = factory.Logs.AllMessages;
        logs.Count(m => m.Contains("unreadable job event", StringComparison.Ordinal)).Should().Be(4);
        logs.Should().NotContain(m => m.Contains("secret-looking", StringComparison.Ordinal));
        factory.Services.GetRequiredService<IConnectedAgents>().IsConnected(agent.AgentId).Should().BeTrue();
    }

    [Fact]
    public async Task Connect_IdentityComesFromTheCertificate_AnotherAgentIsUntouched()
    {
        await using var factory = await StartAsync(postgres);
        using var agent = await EnrolledTestAgent.EnrollAsync(factory, hostname: "vps-01");
        using var other = await EnrolledTestAgent.EnrollAsync(factory, hostname: "vps-02");
        using var client = agent.Connect(factory);

        // The contract carries no agent id: a Hello describing the other machine still updates the sender only.
        var (call, welcome) = await OpenAsync(client, NewHello(hostname: "vps-02", root: "/var/lib/other"));
        using var _ = call;

        welcome.AgentId.Should().Be(agent.AgentId.ToString());
        var untouched = await AgentAsync(factory, other.AgentId);
        untouched.LastSeenAt.Should().BeNull();
        untouched.AllowedRoots.Should().BeEmpty();
        (await AgentAsync(factory, agent.AgentId)).AllowedRoots.Should().Contain("/var/lib/other");
        var registry = factory.Services.GetRequiredService<IConnectedAgents>();
        registry.IsConnected(agent.AgentId).Should().BeTrue();
        registry.IsConnected(other.AgentId).Should().BeFalse();
    }

    [Fact]
    public async Task Connect_NewStream_ReplacesThePreviousOne()
    {
        await using var factory = await StartAsync(postgres);
        using var agent = await EnrolledTestAgent.EnrollAsync(factory);
        using var firstClient = agent.Connect(factory);
        using var secondClient = agent.Connect(factory);
        var (first, _) = await OpenAsync(firstClient);
        using var firstCall = first;

        var (second, _) = await OpenAsync(secondClient);
        using var secondCall = second;

        var read = async () => await first.ResponseStream.MoveNext(Ct);
        var closed = (await read.Should().ThrowAsync<RpcException>()).Which;
        closed.StatusCode.Should().Be(StatusCode.Aborted);
        closed.Status.Detail.Should().Be(AgentGatewayGrpcService.ReplacedMessage);
        var registry = factory.Services.GetRequiredService<IConnectedAgents>();
        registry.IsConnected(agent.AgentId).Should().BeTrue("the newer stream stays registered");
        registry.Count.Should().Be(1);

        // The newer stream still works.
        await second.RequestStream.WriteAsync(Message(new Heartbeat { TimestampUnixMs = 1 }), Ct);
        await second.RequestStream.CompleteAsync();
        (await second.ResponseStream.MoveNext(Ct)).Should().BeFalse();
        await EventuallyAsync(() => Task.FromResult(!registry.IsConnected(agent.AgentId)));
    }

    [Fact]
    public async Task Connect_AgentOfAnotherTenant_IsUpdatedInItsOwnTenant()
    {
        await using var factory = await StartAsync(postgres);
        var tenantId = await TestTenants.CreateAsync(factory, "second");
        using var agent = await EnrolledTestAgent.EnrollAsync(factory, tenantId);
        using var client = agent.Connect(factory);

        var (call, welcome) = await OpenAsync(client);
        using var _ = call;

        welcome.AgentId.Should().Be(agent.AgentId.ToString());
        (await AgentAsync(factory, agent.AgentId, tenantId)).LastSeenAt.Should().NotBeNull();
        (await InTenantAsync(factory, db => db.Agents.CountAsync(Ct))).Should().Be(0, "the default tenant does not see the agent");
    }
}
