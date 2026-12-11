using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BackupHub.Agent.Configuration;
using BackupHub.Agent.Enrollment;
using BackupHub.Agent.Hosting;
using BackupHub.Agent.Identity;
using BackupHub.Application.Agents;
using BackupHub.Contracts;
using BackupHub.Contracts.V1;
using BackupHub.Domain.Agents;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Security;
using BackupHub.Domain.Tenants;
using BackupHub.Infrastructure.Persistence;
using BackupHub.Server.IntegrationTests.Infrastructure;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BackupHub.Server.IntegrationTests;

/// <summary>
/// Phase 02, sub-step 02b-1b: the real agent, in service mode, connects to the real server and stays connected. It is
/// online within 5 s of its start, sends heartbeats at the interval of the Welcome, reconnects when its stream is
/// replaced and stops for good when the server refuses its identity. Sub-step 02b-2a: it renews its certificate alone
/// once within the renewal window and reconnects with the new one; no key or token reaches the logs. Sub-step 02b-2b:
/// a stopped agent goes offline, comes back online on restart, and stops for good once revoked. Sub-step 03b: the UI
/// browses the real agent's directories through the server, within its roots, page by page, audited once per minute.
/// Sub-step 04a-2: the UI tests a destination through the real agent, which fetches the secrets and runs a fake rclone.
/// </summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class AgentConnectionTests(PostgresFixture postgres) : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _agentData = Directory.CreateTempSubdirectory("bh-agent-").FullName;
    private string? _browseRoot;
    private readonly TestLogSink _agentLogs = new();
    private ILoggerFactory? _loggerFactory;
    private string? _enrollmentToken;

    public void Dispose()
    {
        _loggerFactory?.Dispose();
        if (_browseRoot is not null)
        {
            Directory.Delete(_browseRoot, recursive: true);
        }
    }

    private static async Task<ServerFactory> StartServerAsync(PostgresFixture postgres, IDictionary<string, string?>? more = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["BackupHub:Agents:SubjectAltNames"] = "127.0.0.1",
            ["BackupHub:Agents:HeartbeatInterval"] = "00:00:05",
        };
        foreach (var (key, value) in more ?? new Dictionary<string, string?>())
        {
            settings[key] = value;
        }

        var factory = await ServerFactory.CreateAsync(postgres, settings);
        factory.StartKestrel();
        return factory;
    }

    private Dictionary<string, string?> AgentSettings(ServerFactory factory, string caFingerprint, string? resticPath = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["serverUrl"] = $"https://127.0.0.1:{factory.AgentsPort}",
            ["caFingerprint"] = caFingerprint,
            ["dataDirectory"] = _agentData,
            ["allowedRoots:0"] = _agentData,
            ["rclonePath"] = Path.Combine(_agentData, "missing-rclone"),
        };
        if (resticPath is not null)
        {
            settings["resticPath"] = resticPath;
        }

        return settings;
    }

    /// <summary>Enrols the agent through the real <c>Enroll</c> RPC, as the <c>enroll</c> command does.</summary>
    private async Task<(Guid AgentId, string CaFingerprint)> EnrollAsync(ServerFactory factory)
    {
        CreatedEnrollmentToken token;
        await using (var scope = TestTenants.Scope(factory))
        {
            token = await scope.ServiceProvider.GetRequiredService<IEnrollmentTokens>().CreateAsync("agent", Guid.NewGuid(), Ct);
        }

        _enrollmentToken = token.Token;

        _loggerFactory ??= LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(_agentLogs));
        var options = new AgentOptions
        {
            ServerUrl = new Uri($"https://127.0.0.1:{factory.AgentsPort}"),
            CaFingerprint = token.CaFingerprint,
            DataDirectory = _agentData,
        };
        var agentId = await new AgentEnroller(Options.Create(options), _loggerFactory.CreateLogger<AgentEnroller>()).EnrollAsync(token.Token, Ct);
        return (agentId, token.CaFingerprint);
    }

    /// <summary>The agent in service mode (<c>run</c>), configured as by <c>agent.json</c>.</summary>
    private IHost AgentService(Dictionary<string, string?> settings)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
        builder.Configuration.AddInMemoryCollection(settings);
        builder.Logging.SetMinimumLevel(LogLevel.Trace).AddProvider(_agentLogs);
        AgentHost.AddAgentServices(builder.Services, builder.Configuration);
        AgentHost.AddRunServices(builder.Services);
        return builder.Build();
    }

    private static async Task<T> InTenantAsync<T>(ServerFactory factory, Func<BackupHubDbContext, Task<T>> query)
    {
        await using var scope = TestTenants.Scope(factory);
        return await query(scope.ServiceProvider.GetRequiredService<BackupHubDbContext>());
    }

    private static Task<Domain.Agents.Agent> StoredAgentAsync(ServerFactory factory, Guid agentId) =>
        InTenantAsync(factory, db => db.Agents.AsNoTracking().SingleAsync(a => a.Id == agentId, Ct));

    private static async Task EventuallyAsync(Func<Task<bool>> condition, TimeSpan within)
    {
        var deadline = DateTime.UtcNow.Add(within);
        while (!await condition())
        {
            DateTime.UtcNow.Should().BeBefore(deadline, $"the condition should be met within {within.TotalSeconds} s");
            await Task.Delay(20, Ct);
        }
    }

    private int Count(string fragment) => _agentLogs.AllMessages.Count(m => m.Contains(fragment, StringComparison.Ordinal));

    /// <summary>A stand-in for restic (Linux and macOS: Windows does not run shell scripts).</summary>
    private string? FakeRestic()
    {
        if (OperatingSystem.IsWindows())
        {
            return null;
        }

        var path = Path.Combine(_agentData, "restic");
        File.WriteAllText(path, "#!/bin/sh\necho 'restic 0.18.0 compiled with go1.24.1 on linux/amd64'\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        return path;
    }

    [Fact]
    public async Task Agent_IsOnlineWithinFiveSecondsOfItsStart_ThenSendsHeartbeats()
    {
        await using var factory = await StartServerAsync(postgres);
        var (agentId, caFingerprint) = await EnrollAsync(factory);
        var restic = FakeRestic();
        using var agent = AgentService(AgentSettings(factory, caFingerprint, restic));
        var connected = factory.Services.GetRequiredService<IConnectedAgents>();

        var watch = Stopwatch.StartNew();
        await agent.StartAsync(Ct);
        await EventuallyAsync(
            async () => connected.IsConnected(agentId) && (await StoredAgentAsync(factory, agentId)).LastSeenAt is not null,
            TimeSpan.FromSeconds(10));
        watch.Stop();

        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5), "an agent must be online within 5 s of its start (PHASE-02)");
        var afterHello = await StoredAgentAsync(factory, agentId);
        afterHello.ResticVersion.Should().Be(restic is null ? string.Empty : "0.18.0");
        afterHello.RcloneVersion.Should().BeEmpty("a missing rclone is reported empty, without error");
        afterHello.AllowedRoots.Should().Equal(_agentData);

        // The Welcome asks for a heartbeat every 5 s.
        await EventuallyAsync(
            async () => (await StoredAgentAsync(factory, agentId)).LastSeenAt > afterHello.LastSeenAt,
            TimeSpan.FromSeconds(10));
        Count("Heartbeat sent").Should().BeGreaterThanOrEqualTo(1);

        await agent.StopAsync(Ct);
        agent.Services.GetRequiredService<AgentExitStatus>().ExitCode.Should().Be(AgentExitStatus.Success);
        await EventuallyAsync(() => Task.FromResult(!connected.IsConnected(agentId)), TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ReplacedStream_IsAbortedAndTheAgentReconnects()
    {
        await using var factory = await StartServerAsync(postgres);
        var (agentId, caFingerprint) = await EnrollAsync(factory);
        using var agent = AgentService(AgentSettings(factory, caFingerprint));
        var connected = factory.Services.GetRequiredService<IConnectedAgents>();
        await agent.StartAsync(Ct);
        await EventuallyAsync(() => Task.FromResult(Count("connected, heartbeat every") == 1), TimeSpan.FromSeconds(10));

        // Another stream with the same identity replaces the agent's one; the agent comes back and replaces it in turn.
        using var identity = new AgentIdentityStore(_agentData).Load();
        using var intruder = AgentChannelClient.Create("127.0.0.1", factory.AgentsPort, caFingerprint, identity!.Certificate);
        using var call = intruder.Gateway.Connect(cancellationToken: Ct);
        await call.RequestStream.WriteAsync(new AgentMessage
        {
            Hello = new Hello { ProtocolVersion = AgentProtocol.Version, Info = AgentInfoFactory.Create(), ScheduleRevision = FakeAgent.NoJobsScheduleRevision },
        }, Ct);
        (await call.ResponseStream.MoveNext(Ct)).Should().BeTrue();

        await EventuallyAsync(() => Task.FromResult(Count("connected, heartbeat every") == 2), TimeSpan.FromSeconds(10));
        Count("Aborted").Should().BeGreaterThanOrEqualTo(1);
        var read = async () => await call.ResponseStream.MoveNext(Ct);
        (await read.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.Aborted);
        connected.IsConnected(agentId).Should().BeTrue();

        await agent.StopAsync(Ct);
    }

    [Fact]
    public async Task StoppedAgent_GoesOffline_ComesBackOnRestart_AndStopsForGoodWhenRevoked()
    {
        await using var factory = await StartServerAsync(postgres);
        var (agentId, caFingerprint) = await EnrollAsync(factory);
        using var events = factory.Services.GetRequiredService<IAgentEvents>().Subscribe(Tenant.DefaultId);
        var settings = AgentSettings(factory, caFingerprint);

        async Task<AgentPresenceState> NextStateAsync(TimeSpan within)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            cts.CancelAfter(within);
            var presenceEvent = await events.Reader.ReadAsync(cts.Token);
            presenceEvent.AgentId.Should().Be(agentId);
            return presenceEvent.State;
        }

        using (var first = AgentService(settings))
        {
            await first.StartAsync(Ct);
            (await NextStateAsync(TimeSpan.FromSeconds(10))).Should().Be(AgentPresenceState.Online);
            var watch = Stopwatch.StartNew();
            await first.StopAsync(Ct);
            (await NextStateAsync(TimeSpan.FromSeconds(90))).Should().Be(AgentPresenceState.Offline);
            watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(90), "a stopped agent is shown offline within 90 s (PHASE-02)");
        }

        using var restarted = AgentService(settings);
        var stopping = restarted.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        await restarted.StartAsync(Ct);
        (await NextStateAsync(TimeSpan.FromSeconds(10))).Should().Be(AgentPresenceState.Online);

        await using (var scope = TestTenants.Scope(factory))
        {
            (await scope.ServiceProvider.GetRequiredService<IAgentRevocation>().RevokeAsync(agentId, Guid.NewGuid(), Ct))
                .Should().Be(AgentRevocationOutcome.Revoked);
        }

        await EventuallyAsync(() => Task.FromResult(stopping.IsCancellationRequested), TimeSpan.FromSeconds(10));
        await restarted.StopAsync(Ct);
        restarted.Services.GetRequiredService<AgentExitStatus>().ExitCode.Should().Be(AgentExitStatus.IdentityRefused);
        _agentLogs.Messages.Should().Contain(m => m.Contains("refuses the identity", StringComparison.Ordinal));
        factory.Services.GetRequiredService<IConnectedAgents>().IsConnected(agentId).Should().BeFalse();
    }

    [Fact]
    public async Task RefusedIdentity_StopsTheAgentWithoutRetrying()
    {
        await using var factory = await StartServerAsync(postgres);
        var (agentId, caFingerprint) = await EnrollAsync(factory);
        await InTenantAsync(factory, db => db.Agents
            .Where(a => a.Id == agentId)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.Status, AgentStatus.Revoked), Ct));
        using var agent = AgentService(AgentSettings(factory, caFingerprint));
        var stopping = agent.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;

        await agent.StartAsync(Ct);
        await EventuallyAsync(() => Task.FromResult(stopping.IsCancellationRequested), TimeSpan.FromSeconds(10));
        await agent.StopAsync(Ct);

        agent.Services.GetRequiredService<AgentExitStatus>().ExitCode.Should().Be(AgentExitStatus.IdentityRefused);
        Count("Connecting to").Should().Be(1, "a refused identity is not retried");
        Count("Reconnecting").Should().Be(0);
        _agentLogs.Messages.Should().Contain(m => m.Contains("refuses the identity", StringComparison.Ordinal));
        (await StoredAgentAsync(factory, agentId)).LastSeenAt.Should().BeNull();
    }

    [Fact]
    public async Task Agent_RenewsItsCertificateWithinTheWindow_AndReconnectsWithIt()
    {
        await using var factory = await StartServerAsync(postgres, new Dictionary<string, string?>
        {
            ["BackupHub:Agents:CertificateLifetime"] = "01:00:00",
            ["BackupHub:Agents:CertificateRenewalWindow"] = "00:30:00",
        });
        var (agentId, caFingerprint) = await EnrollAsync(factory);
        using var enrolled = new AgentIdentityStore(_agentData).Load()!;
        var enrolledKey = KeyFileLines();

        // As if the certificate had aged: one hour left within a window of one day. The next ones last two days.
        var agentsOptions = factory.Services.GetRequiredService<IOptions<BackupHub.Infrastructure.Agents.AgentsOptions>>().Value;
        agentsOptions.CertificateRenewalWindow = TimeSpan.FromDays(1);
        agentsOptions.CertificateLifetime = TimeSpan.FromDays(2);
        using var agent = AgentService(AgentSettings(factory, caFingerprint));
        var connected = factory.Services.GetRequiredService<IConnectedAgents>();

        await agent.StartAsync(Ct);
        await EventuallyAsync(() => Task.FromResult(Count("connected, heartbeat every") == 2), TimeSpan.FromSeconds(15));

        using var renewed = new AgentIdentityStore(_agentData).Load()!;
        renewed.AgentId.Should().Be(agentId);
        renewed.Certificate.SerialNumber.Should().NotBe(enrolled.Certificate.SerialNumber);
        renewed.Certificate.NotAfter.ToUniversalTime().Should().BeCloseTo(DateTime.UtcNow.AddDays(2), TimeSpan.FromMinutes(5));
        var renewedKey = KeyFileLines();
        renewedKey.Should().NotIntersectWith(enrolledKey, "a renewal replaces the key");
        Directory.GetFiles(Path.Combine(_agentData, AgentIdentityStore.DirectoryName), "agent.next.*").Should().BeEmpty();
        Count("Reconnecting with the renewed certificate").Should().Be(1);
        connected.IsConnected(agentId).Should().BeTrue();

        // The agent uses the new certificate: the enrolment one is refused from now on.
        using (var stale = AgentChannelClient.Create("127.0.0.1", factory.AgentsPort, caFingerprint, enrolled.Certificate))
        {
            using var call = stale.Gateway.Connect(cancellationToken: Ct);
            var hello = async () =>
            {
                await call.RequestStream.WriteAsync(new AgentMessage { Hello = new Hello { ProtocolVersion = AgentProtocol.Version, Info = AgentInfoFactory.Create() } }, Ct);
                await call.ResponseStream.MoveNext(Ct);
            };
            (await hello.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.Unauthenticated);
        }

        await agent.StopAsync(Ct);
        agent.Services.GetRequiredService<AgentExitStatus>().ExitCode.Should().Be(AgentExitStatus.Success);

        // No secret in the logs of either side: enrollment token, private keys (PHASE-02).
        string[] secrets = [_enrollmentToken!, "PRIVATE KEY", .. enrolledKey, .. renewedKey];
        foreach (var secret in secrets)
        {
            _agentLogs.AllMessages.Should().NotContain(m => m.Contains(secret, StringComparison.Ordinal));
            factory.Logs.AllMessages.Should().NotContain(m => m.Contains(secret, StringComparison.Ordinal));
        }
    }

    /// <summary>The base64 lines of the stored PKCS#8 key (these tests need Docker, hence Linux).</summary>
    [Fact]
    public async Task Ui_BrowsesTheRealAgent_WithinItsRoots_PageByPage_AndIsAuditedOncePerMinute()
    {
        await using var factory = await StartServerAsync(postgres, new Dictionary<string, string?>
        {
            // Plain HTTP for the UI: the test client does not trust the generated certificate.
            ["BackupHub:Ui:AllowInsecureHttp"] = "true",
            ["BackupHub:Ui:HttpsPort"] = string.Empty,
        });
        var (agentId, caFingerprint) = await EnrollAsync(factory);
        _browseRoot = Directory.CreateTempSubdirectory("bh-browse-").FullName;
        Directory.CreateDirectory(Path.Combine(_browseRoot, "data"));
        for (var i = 0; i < 250; i++)
        {
            await File.WriteAllTextAsync(Path.Combine(_browseRoot, $"file-{i:D4}.txt"), "secret content", Ct);
        }

        var escapes = !OperatingSystem.IsWindows();
        if (escapes)
        {
            File.CreateSymbolicLink(Path.Combine(_browseRoot, "escape"), Path.GetDirectoryName(_agentData)!);
        }

        var settings = AgentSettings(factory, caFingerprint);
        settings["allowedRoots:0"] = _browseRoot;
        using var agent = AgentService(settings);
        var connected = factory.Services.GetRequiredService<IConnectedAgents>();
        await agent.StartAsync(Ct);
        await EventuallyAsync(() => Task.FromResult(connected.IsConnected(agentId)), TimeSpan.FromSeconds(10));

        var user = await TestUsers.CreateAsync(factory, Roles.Viewer);
        using var ui = ApiClient.ForUrl(new Uri($"http://127.0.0.1:{factory.HttpPort}"));
        await ui.SignInAsync(user);
        string Url(string path, string? token = null) =>
            $"/api/v1/agents/{agentId}/fs?path={Uri.EscapeDataString(path)}" + (token is null ? string.Empty : $"&pageToken={Uri.EscapeDataString(token)}");

        // The roots, as written in agent.json.
        using (var response = await ui.GetAsync($"/api/v1/agents/{agentId}/fs"))
        {
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var roots = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
            roots.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("name").GetString()).Should().Equal(_browseRoot);
        }

        // Every entry, page by page: directories first, then the rest, nothing repeated or missed.
        var names = new List<string>();
        string? next = null;
        var pages = 0;
        do
        {
            using var response = await ui.GetAsync(Url(_browseRoot, next));
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var page = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
            var entries = page.GetProperty("entries").EnumerateArray().ToList();
            entries.Count.Should().BeLessThanOrEqualTo(200);
            names.AddRange(entries.Select(e => e.GetProperty("name").GetString()!));
            next = page.GetProperty("nextPageToken").GetString();
            pages++;
        }
        while (next is not null);

        pages.Should().Be(2);
        names[0].Should().Be("data");
        names.Should().OnlyHaveUniqueItems().And.HaveCount(escapes ? 252 : 251);
        names.Where(n => n.StartsWith("file-", StringComparison.Ordinal)).Should().HaveCount(250);

        async Task ShouldBeRefusedAsync(string path, HttpStatusCode status, string code)
        {
            using var response = await ui.GetAsync(Url(path));
            response.StatusCode.Should().Be(status, path);
            (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString().Should().Be(code);
        }

        await ShouldBeRefusedAsync(_agentData, HttpStatusCode.Forbidden, "forbidden_path");
        await ShouldBeRefusedAsync(Path.Combine(_browseRoot, "missing"), HttpStatusCode.NotFound, "path_not_found");
        await ShouldBeRefusedAsync(_browseRoot + Path.DirectorySeparatorChar + ".." + Path.DirectorySeparatorChar + "x", HttpStatusCode.BadRequest, "invalid_path");
        if (escapes)
        {
            await ShouldBeRefusedAsync(Path.Combine(_browseRoot, "escape"), HttpStatusCode.Forbidden, "forbidden_path");
        }

        // Two pages of the same directory within the minute: one audit entry.
        await using (var scope = TestTenants.Scope(factory))
        {
            var audit = await scope.ServiceProvider.GetRequiredService<BackupHubDbContext>().AuditEntries.AsNoTracking()
                .Where(e => e.Action == AuditAction.AgentDirectoryBrowsed && e.AgentId == agentId)
                .ToListAsync(Ct);
            audit.Where(e => e.Target == _browseRoot).Should().ContainSingle().Which.Success.Should().BeTrue();
            audit.Where(e => e.Target == _agentData).Should().ContainSingle().Which.Success.Should().BeFalse();
            audit.Should().OnlyContain(e => e.UserId == user.Id);
        }

        factory.Logs.AllMessages.Should().NotContain(m => m.Contains("file-0123", StringComparison.Ordinal), "no file name in the server logs");
        factory.Logs.AllMessages.Should().NotContain(m => m.Contains("secret content", StringComparison.Ordinal));

        // Stopped: the UI gets a clear answer at once, not a wait.
        await agent.StopAsync(Ct);
        await EventuallyAsync(() => Task.FromResult(!connected.IsConnected(agentId)), TimeSpan.FromSeconds(10));
        await ShouldBeRefusedAsync(_browseRoot, HttpStatusCode.Conflict, "agent_offline");
    }

    [Fact]
    public async Task Ui_TestsADestination_ThroughTheRealAgent_WithTheSecretsInRclonesEnvironmentOnly()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("A shell script stands for rclone.");
        }

        const string clientSecret = "GOCSPX-e2e-client-secret";
        const string refreshToken = "1//e2e-refresh-token";
        await using var factory = await StartServerAsync(postgres, new Dictionary<string, string?>
        {
            ["BackupHub:Ui:AllowInsecureHttp"] = "true",
            ["BackupHub:Ui:HttpsPort"] = string.Empty,
        });
        var (agentId, caFingerprint) = await EnrollAsync(factory);
        var calls = Path.Combine(_agentData, "rclone-calls");
        var rclone = Path.Combine(_agentData, "rclone");
        await File.WriteAllTextAsync(rclone, $"""
            #!/bin/sh
            [ "$1" = version ] && exit 0
            printf '%s\n' "$@" > '{calls}.args'
            export -p > '{calls}.env'
            if [ -f '{calls}.fail' ]; then
              echo "Failed to lsd: invalid_client for $RCLONE_CONFIG_BHGDRIVE_CLIENT_SECRET" >&2
              exit 1
            fi
            [ "$1" = lsd ] && [ "$2" = bhgdrive: ] && [ "$RCLONE_CONFIG_BHGDRIVE_CLIENT_SECRET" = '{clientSecret}' ] || exit 9
            """.ReplaceLineEndings("\n"), Ct);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(rclone, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }

        var settings = AgentSettings(factory, caFingerprint);
        settings["rclonePath"] = rclone;
        using var agent = AgentService(settings);
        var connected = factory.Services.GetRequiredService<IConnectedAgents>();
        await agent.StartAsync(Ct);
        await EventuallyAsync(() => Task.FromResult(connected.IsConnected(agentId)), TimeSpan.FromSeconds(10));

        var admin = await TestUsers.CreateAsync(factory, Roles.Admin);
        using var ui = ApiClient.ForUrl(new Uri($"http://127.0.0.1:{factory.HttpPort}"));
        await ui.SignInAsync(admin);
        Guid destinationId;
        using (var created = await ui.PostAsync("/api/v1/destinations", new { name = "Drive", clientId = "id.apps.googleusercontent.com", clientSecret }))
        {
            destinationId = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
        }

        var token = $$"""{"access_token":"ya29.e2e-access","token_type":"Bearer","refresh_token":"{{refreshToken}}","expiry":"2099-01-01T00:00:00Z"}""";
        (await ui.SendAsync(HttpMethod.Put, $"/api/v1/destinations/{destinationId}/token", new { token })).StatusCode.Should().Be(HttpStatusCode.OK);

        using (var response = await ui.PostAsync($"/api/v1/destinations/{destinationId}/test?agentId={agentId}"))
        {
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("succeeded").GetBoolean().Should().BeTrue();
        }

        var arguments = await File.ReadAllTextAsync(calls + ".args", Ct);
        arguments.Should().NotContain(clientSecret).And.NotContain(refreshToken);
        var environment = await File.ReadAllTextAsync(calls + ".env", Ct);
        environment.Should().Contain(refreshToken).And.NotContain("export PATH=").And.NotContain("export HOME=");

        // A refused destination: the test fails with rclone's last line, the secret masked.
        await File.WriteAllTextAsync(calls + ".fail", string.Empty, Ct);
        using (var response = await ui.PostAsync($"/api/v1/destinations/{destinationId}/test?agentId={agentId}"))
        {
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var json = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
            json.GetProperty("succeeded").GetBoolean().Should().BeFalse();
            json.GetProperty("message").GetString().Should().Be("Failed to lsd: invalid_client for ***");
        }

        _agentLogs.AllMessages.Concat(factory.Logs.AllMessages)
            .Should().NotContain(m => m.Contains(clientSecret, StringComparison.Ordinal) || m.Contains(refreshToken, StringComparison.Ordinal));
        await agent.StopAsync(Ct);
    }

    [Fact]
    public async Task ServerStopped_TheAgentRunsItsScheduledJobs_AndTheFullHistoryAppearsOnce_WhenTheServerIsBack()
    {
        // PHASE-05 acceptance criterion (05a-3): secrets from the encrypted local cache, events kept on disk.
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Shell scripts stand for restic and rclone.");
            return;
        }

        var serverSettings = new Dictionary<string, string?>
        {
            ["BackupHub:Ui:AllowInsecureHttp"] = "true",
            ["BackupHub:Ui:HttpsPort"] = string.Empty,
        };
        await using var first = await StartServerAsync(postgres, serverSettings);
        var (agentId, caFingerprint) = await EnrollAsync(first);

        _browseRoot = Directory.CreateTempSubdirectory("bh-source-").FullName;
        var docs = Directory.CreateDirectory(Path.Combine(_browseRoot, "docs")).FullName;
        await File.WriteAllTextAsync(Path.Combine(docs, "a.txt"), "a", Ct);
        var backups = Path.Combine(_agentData, "backup-calls");
        var restic = Path.Combine(_agentData, "restic");
        await File.WriteAllTextAsync(restic, $$"""
            #!/bin/sh
            for a in "$@"; do
              case "$a" in
                version) echo 'restic 0.18.0 compiled with go1.24.1 on linux/amd64'; exit 0;;
                snapshots) exit 0;;
                backup)
                  [ -n "$RESTIC_PASSWORD" ] || exit 9
                  echo backup >> '{{backups}}'
                  echo '{"message_type":"summary","files_new":1,"files_changed":0,"files_unmodified":0,"data_added":1,"total_files_processed":1,"total_bytes_processed":1,"total_duration":0.1,"snapshot_id":"4b6f0d1c8e2a7f3b9c5d1e0f2a4b6c8d0e1f3a5b7c9d1e3f5a7b9c1d3e5f7a9b"}'
                  exit 0;;
              esac
            done
            exit 1
            """.ReplaceLineEndings("\n"), Ct);
        var rclone = Path.Combine(_agentData, "rclone");
        await File.WriteAllTextAsync(rclone, "#!/bin/sh\nexit 0\n", Ct);
        foreach (var tool in new[] { restic, rclone })
        {
            File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }

        var settings = AgentSettings(first, caFingerprint, restic);
        settings["rclonePath"] = rclone;
        settings["allowedRoots:0"] = _browseRoot;
        var connected = first.Services.GetRequiredService<IConnectedAgents>();
        using (var agent = AgentService(settings))
        {
            await agent.StartAsync(Ct);
            await EventuallyAsync(() => Task.FromResult(connected.IsConnected(agentId)), TimeSpan.FromSeconds(10));

            var admin = await TestUsers.CreateAsync(first, Roles.Admin);
            using var ui = ApiClient.ForUrl(new Uri($"http://127.0.0.1:{first.HttpPort}"));
            await ui.SignInAsync(admin);
            Guid destinationId;
            using (var created = await ui.PostAsync("/api/v1/destinations", new { name = "Drive", clientId = "id.apps.googleusercontent.com", clientSecret = "GOCSPX-offline" }))
            {
                destinationId = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
            }

            var token = """{"access_token":"ya29.offline","token_type":"Bearer","refresh_token":"1//offline-refresh","expiry":"2099-01-01T00:00:00Z"}""";
            (await ui.SendAsync(HttpMethod.Put, $"/api/v1/destinations/{destinationId}/token", new { token })).StatusCode.Should().Be(HttpStatusCode.OK);

            // Daily, 12 hours away: only the catch-up at start runs it during the test.
            var hour = (DateTime.UtcNow.Hour + 12) % 24;
            Guid jobId;
            using (var created = await ui.PostAsync("/api/v1/jobs", new
            {
                agentId,
                destinationId,
                name = "Documents",
                sources = JobTestKit.Paths(docs),
                schedule = new { cron = $"0 {hour} * * *", timeZone = "UTC", catchUp = true },
            }))
            {
                created.StatusCode.Should().Be(HttpStatusCode.Created);
                jobId = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("job").GetProperty("id").GetGuid();
            }

            var schedule = agent.Services.GetRequiredService<Agent.Jobs.ScheduleState>();
            await EventuallyAsync(() => Task.FromResult(schedule.Jobs.Count == 1), TimeSpan.FromSeconds(10));

            // A manual run while the server is up: its secrets go to the cache.
            using (var run = await ui.PostAsync($"/api/v1/jobs/{jobId}/run"))
            {
                run.StatusCode.Should().Be(HttpStatusCode.Accepted);
            }

            await EventuallyAsync(
                async () => await InTenantAsync(first, db => db.JobRuns.AnyAsync(r => r.JobId == jobId && r.Status == Domain.Jobs.RunStatus.Succeeded, Ct)),
                TimeSpan.FromSeconds(15));
            File.Exists(Path.Combine(_agentData, Agent.Jobs.JobSecretCache.FileName)).Should().BeTrue();
            await agent.StopAsync(Ct);
        }

        // The server stops; the agent restarts and catches up a missed occurrence on its own.
        await first.DisposeAsync();
        var statePath = Path.Combine(_agentData, Agent.Jobs.JobLocalState.FileName);
        var state = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(statePath, Ct))!;
        var history = state["jobs"]!.AsObject().Single().Value!;
        history["firstSeen"] = DateTimeOffset.UtcNow.AddDays(-2);
        history["lastSuccess"] = DateTimeOffset.UtcNow.AddDays(-2);
        await File.WriteAllTextAsync(statePath, state.ToJsonString(), Ct);

        using (var offline = AgentService(settings))
        {
            await offline.StartAsync(Ct);
            var outbox = offline.Services.GetRequiredService<Agent.Jobs.JobEventOutbox>();
            await EventuallyAsync(
                () => Task.FromResult(outbox.Pending.Any(e => e.Type == JobEventType.Succeeded && e.Trigger == RunTrigger.Scheduled)),
                TimeSpan.FromSeconds(20));
            outbox.Pending.Select(e => e.Type).Should().Equal(JobEventType.Started, JobEventType.Succeeded);
            Count("secrets from the local cache").Should().Be(1);
            await offline.StopAsync(Ct);
        }

        (await File.ReadAllLinesAsync(backups, Ct)).Should().HaveCount(2, "the manual run, then the scheduled one without the server");
        File.Exists(Path.Combine(_agentData, Agent.Jobs.JobEventStore.FileName)).Should().BeTrue("the events survive the agent's restart");

        // The server comes back on the same database and ports: the agent replays its events.
        var restart = new Dictionary<string, string?>(serverSettings)
        {
            ["BackupHub:Agents:SubjectAltNames"] = "127.0.0.1",
            ["BackupHub:Agents:HeartbeatInterval"] = "00:00:05",
            ["BackupHub:Agents:Port"] = first.AgentsPort.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["BackupHub:Ui:HttpPort"] = first.HttpPort.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        await using var second = await ServerFactory.CreateAsync(postgres, restart, first.DataDirectory, first.ConnectionString);
        second.StartKestrel();
        using (var back = AgentService(settings))
        {
            await back.StartAsync(Ct);
            await EventuallyAsync(
                async () => await InTenantAsync(second, db => db.JobRuns.AnyAsync(r => r.Trigger == Domain.Jobs.RunTrigger.Scheduled && r.Status == Domain.Jobs.RunStatus.Succeeded, Ct)),
                TimeSpan.FromSeconds(20));
            await EventuallyAsync(() => Task.FromResult(back.Services.GetRequiredService<Agent.Jobs.JobEventOutbox>().Pending.Count == 0), TimeSpan.FromSeconds(10));
            await back.StopAsync(Ct);
        }

        var runs = await InTenantAsync(second, db => db.JobRuns.AsNoTracking().OrderBy(r => r.StartedAt).ToListAsync(Ct));
        runs.Select(r => (r.Trigger, r.Status)).Should().Equal(
            (Domain.Jobs.RunTrigger.Manual, Domain.Jobs.RunStatus.Succeeded),
            (Domain.Jobs.RunTrigger.Scheduled, Domain.Jobs.RunStatus.Succeeded));
        File.Exists(Path.Combine(_agentData, Agent.Jobs.JobEventStore.FileName)).Should().BeFalse("everything was delivered");
        _agentLogs.AllMessages.Should().NotContain(m => m.Contains("1//offline-refresh", StringComparison.Ordinal));
    }

    private string[] KeyFileLines() =>
        File.ReadAllLines(Path.Combine(_agentData, AgentIdentityStore.DirectoryName, AgentIdentityStore.KeyFileName))
            .Where(l => l.Length >= 16 && !l.StartsWith("-----", StringComparison.Ordinal))
            .ToArray();
}
