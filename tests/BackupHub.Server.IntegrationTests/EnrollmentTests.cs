using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using BackupHub.Application.Agents;
using BackupHub.Contracts;
using BackupHub.Domain.Agents;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Security;
using BackupHub.Domain.Tenants;
using BackupHub.Infrastructure.Persistence;
using BackupHub.Server.Agents;
using BackupHub.Server.IntegrationTests.Infrastructure;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BackupHub.Server.IntegrationTests;

/// <summary>
/// Phase 02, sub-step 02a-1: enrollment tokens (API), the <c>Enroll</c> RPC on the agents channel, CA fingerprint
/// pinning by the client, generic refusals, rate limiting, tenant of the agent, no secret in logs (SECURITY.md S3).
/// </summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class EnrollmentTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<CreatedEnrollmentToken> NewTokenAsync(ServerFactory factory, Guid? tenantId = null, string? label = "test")
    {
        await using var scope = TestTenants.Scope(factory, tenantId);
        return await scope.ServiceProvider.GetRequiredService<IEnrollmentTokens>().CreateAsync(label, Guid.NewGuid(), Ct);
    }

    private static async Task<T> InTenantAsync<T>(ServerFactory factory, Func<BackupHubDbContext, Task<T>> query, Guid? tenantId = null)
    {
        await using var scope = TestTenants.Scope(factory, tenantId);
        return await query(scope.ServiceProvider.GetRequiredService<BackupHubDbContext>());
    }

    private static async Task<List<AuditEntry>> AuditAsync(ServerFactory factory) =>
        await InTenantAsync(factory, db => db.AuditEntries.IgnoreQueryFilters().AsNoTracking().OrderBy(e => e.Timestamp).ToListAsync(Ct));

    [Fact]
    public async Task Enroll_IssuesACertificateAndConsumesTheToken()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        factory.StartKestrel();
        var token = await NewTokenAsync(factory);
        using var client = AgentChannelClient.Create("127.0.0.1", factory.AgentsPort, token.CaFingerprint);

        var response = await client.Enrollment.EnrollAsync(AgentChannelClient.Request(token.Token), cancellationToken: Ct);

        // The client found the CA in the chain sent by the server, with the fingerprint given with the token.
        client.PinnedCa.Should().NotBeNull();
        response.CaCertificateDer.ToByteArray().Should().Equal(client.PinnedCa!.RawData);
        var agentId = Guid.Parse(response.AgentId);
        using var certificate = X509CertificateLoader.LoadCertificate(response.CertificateDer.ToByteArray());
        certificate.Subject.Should().Be($"CN={agentId:D}");
        using (var chain = new X509Chain())
        {
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Add(client.PinnedCa);
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.Build(certificate).Should().BeTrue();
        }

        var agent = await InTenantAsync(factory, db => db.Agents.SingleAsync(Ct));
        agent.Id.Should().Be(agentId);
        agent.TenantId.Should().Be(Tenant.DefaultId);
        agent.Status.Should().Be(AgentStatus.Active);
        agent.Name.Should().Be("vps-01");
        var stored = await InTenantAsync(factory, db => db.AgentCertificates.SingleAsync(Ct));
        stored.AgentId.Should().Be(agentId);
        stored.Thumbprint.Should().Be(certificate.GetCertHashString(HashAlgorithmName.SHA256));
        var consumed = await InTenantAsync(factory, db => db.EnrollmentTokens.SingleAsync(Ct));
        consumed.ConsumedByAgentId.Should().Be(agentId);
        consumed.ConsumedAt.Should().NotBeNull();

        var enrolled = (await AuditAsync(factory)).Single(e => e.Action == AuditAction.AgentEnrolled);
        enrolled.AgentId.Should().Be(agentId);
        enrolled.TenantId.Should().Be(Tenant.DefaultId);
        enrolled.GetDetails().Should().Contain("tokenId", token.Id.ToString());
    }

    [Fact]
    public async Task Enroll_UnknownExpiredOrConsumedToken_GetsTheSameRefusal()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        factory.StartKestrel();
        var used = await NewTokenAsync(factory);
        var expired = EnrollmentTokenSecret.Generate();
        await InTenantAsync(factory, async db =>
        {
            db.EnrollmentTokens.Add(EnrollmentToken.Create(
                Guid.NewGuid(), EnrollmentTokenSecret.Hash(expired), "old", Guid.NewGuid(), DateTimeOffset.UtcNow.AddHours(-2), TimeSpan.FromHours(1)));
            return await db.SaveChangesAsync(Ct);
        });
        using var client = AgentChannelClient.Create("127.0.0.1", factory.AgentsPort, used.CaFingerprint);
        await client.Enrollment.EnrollAsync(AgentChannelClient.Request(used.Token), cancellationToken: Ct);

        var refusals = new List<RpcException>();
        foreach (var token in new[] { used.Token, expired, EnrollmentTokenSecret.Generate(), string.Empty })
        {
            var act = async () => await client.Enrollment.EnrollAsync(AgentChannelClient.Request(token), cancellationToken: Ct);
            refusals.Add((await act.Should().ThrowAsync<RpcException>()).Which);
        }

        refusals.Should().OnlyContain(e => e.StatusCode == StatusCode.PermissionDenied && e.Status.Detail == EnrollmentGrpcService.RefusedMessage);
        (await InTenantAsync(factory, db => db.Agents.CountAsync(Ct))).Should().Be(1);
        var refused = (await AuditAsync(factory)).Where(e => e.Action == AuditAction.AgentEnrollmentRefused).ToList();
        refused.Should().HaveCount(4).And.OnlyContain(e => !e.Success && e.GetDetails()["reason"] == "token");
    }

    [Fact]
    public async Task Enroll_ConcurrentUsesOfOneToken_EnrolOneAgentOnly()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        factory.StartKestrel();
        var token = await NewTokenAsync(factory);
        using var client = AgentChannelClient.Create("127.0.0.1", factory.AgentsPort, token.CaFingerprint);

        var attempts = Enumerable.Range(0, 5).Select(async i =>
        {
            try
            {
                await client.Enrollment.EnrollAsync(AgentChannelClient.Request(token.Token, hostname: $"host-{i}"), cancellationToken: Ct);
                return StatusCode.OK;
            }
            catch (RpcException e)
            {
                return e.StatusCode;
            }
        });
        var results = await Task.WhenAll(attempts);

        results.Count(r => r == StatusCode.OK).Should().Be(1);
        results.Where(r => r != StatusCode.OK).Should().OnlyContain(r => r == StatusCode.PermissionDenied);
        (await InTenantAsync(factory, db => db.Agents.CountAsync(Ct))).Should().Be(1);
    }

    [Fact]
    public async Task Enroll_BadCertificateRequest_IsRefusedAndTheTokenStaysUsable()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        factory.StartKestrel();
        var token = await NewTokenAsync(factory);
        using var client = AgentChannelClient.Create("127.0.0.1", factory.AgentsPort, token.CaFingerprint);

        foreach (var csr in new[] { TestCsr.Rsa(2048), TestCsr.Tampered() })
        {
            var act = async () => await client.Enrollment.EnrollAsync(AgentChannelClient.Request(token.Token, csr), cancellationToken: Ct);
            (await act.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.InvalidArgument);
        }

        var response = await client.Enrollment.EnrollAsync(AgentChannelClient.Request(token.Token), cancellationToken: Ct);
        response.AgentId.Should().NotBeEmpty();
    }

    [Fact]
    public async Task Enroll_InvalidAgentInformation_IsRefused()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        factory.StartKestrel();
        var token = await NewTokenAsync(factory);
        using var client = AgentChannelClient.Create("127.0.0.1", factory.AgentsPort, token.CaFingerprint);
        var request = AgentChannelClient.Request(token.Token);
        request.Info.Os = "plan9";

        var act = async () => await client.Enrollment.EnrollAsync(request, cancellationToken: Ct);

        (await act.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.InvalidArgument);
        (await InTenantAsync(factory, db => db.EnrollmentTokens.SingleAsync(Ct))).ConsumedAt.Should().BeNull();
    }

    [Fact]
    public async Task Enroll_WrongCaFingerprint_TheClientRefusesTheServerAndSendsNothing()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        factory.StartKestrel();
        var token = await NewTokenAsync(factory);
        var wrong = Convert.ToHexString(SHA256.HashData("another CA"u8));
        using var client = AgentChannelClient.Create("127.0.0.1", factory.AgentsPort, wrong);

        var act = async () => await client.Enrollment.EnrollAsync(AgentChannelClient.Request(token.Token), cancellationToken: Ct);

        (await act.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().BeOneOf(StatusCode.Internal, StatusCode.Unavailable);
        client.PinnedCa.Should().BeNull();
        // The TLS handshake failed before any request: the token was never presented.
        (await InTenantAsync(factory, db => db.EnrollmentTokens.SingleAsync(Ct))).ConsumedAt.Should().BeNull();
        (await AuditAsync(factory)).Should().NotContain(e => e.Action == AuditAction.AgentEnrollmentRefused);
    }

    [Fact]
    public async Task Enroll_ServerAddressedByIp_WorksWithTheIpInTheCertificate()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres, new Dictionary<string, string?>
        {
            ["BackupHub:Agents:SubjectAltNames"] = "127.0.0.1",
        });
        factory.StartKestrel();
        var token = await NewTokenAsync(factory);

        using (var byIp = AgentChannelClient.Create("127.0.0.1", factory.AgentsPort, token.CaFingerprint))
        {
            (await byIp.Enrollment.EnrollAsync(AgentChannelClient.Request(token.Token), cancellationToken: Ct)).AgentId.Should().NotBeEmpty();
        }

        // A name that is not in the certificate is refused by the client.
        var other = await NewTokenAsync(factory);
        using var byName = AgentChannelClient.Create("localhost", factory.AgentsPort, other.CaFingerprint);
        var act = async () => await byName.Enrollment.EnrollAsync(AgentChannelClient.Request(other.Token), cancellationToken: Ct);
        (await act.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().BeOneOf(StatusCode.Internal, StatusCode.Unavailable);
    }

    [Fact]
    public async Task Enroll_IsRateLimitedPerAddress()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres, new Dictionary<string, string?>
        {
            ["BackupHub:Agents:EnrollRateLimitPermitLimit"] = "2",
            ["BackupHub:Agents:EnrollRateLimitWindow"] = "01:00:00",
        });
        factory.StartKestrel();
        var token = await NewTokenAsync(factory);
        using var client = AgentChannelClient.Create("127.0.0.1", factory.AgentsPort, token.CaFingerprint);

        var codes = new List<StatusCode>();
        for (var i = 0; i < 3; i++)
        {
            try
            {
                await client.Enrollment.EnrollAsync(AgentChannelClient.Request(EnrollmentTokenSecret.Generate()), cancellationToken: Ct);
                codes.Add(StatusCode.OK);
            }
            catch (RpcException e)
            {
                codes.Add(e.StatusCode);
            }
        }

        codes.Should().Equal(StatusCode.PermissionDenied, StatusCode.PermissionDenied, StatusCode.ResourceExhausted);
    }

    [Fact]
    public async Task Enroll_TheAgentBelongsToTheTenantOfTheToken()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        factory.StartKestrel();
        var other = await TestTenants.CreateAsync(factory, "other");
        var token = await NewTokenAsync(factory, other);
        using var client = AgentChannelClient.Create("127.0.0.1", factory.AgentsPort, token.CaFingerprint);

        var response = await client.Enrollment.EnrollAsync(AgentChannelClient.Request(token.Token), cancellationToken: Ct);

        var agentId = Guid.Parse(response.AgentId);
        (await InTenantAsync(factory, db => db.Agents.AnyAsync(Ct))).Should().BeFalse("the default tenant does not see it");
        (await InTenantAsync(factory, db => db.Agents.SingleAsync(Ct), other)).Id.Should().Be(agentId);
        (await InTenantAsync(factory, db => db.AgentCertificates.SingleAsync(Ct), other)).TenantId.Should().Be(other);
    }

    [Fact]
    public async Task AgentsPort_ServesTheGrpcContractOnly_AndTheUiPortsNeverServeIt()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        factory.StartKestrel();
        var token = await NewTokenAsync(factory);

        using var ca = X509CertificateLoader.LoadCertificateFromFile(Path.Combine(factory.DataDirectory, "ca", "ca.crt"));
        using var http = new HttpClient(new SocketsHttpHandler
        {
            SslOptions = { RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate is not null && AgentChannelTrust.ChainsTo(new X509Certificate2(certificate), ca) },
        })
        {
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        foreach (var path in new[] { "/health/live", "/api/v1/setup/status", "/" })
        {
            using var response = await http.GetAsync(new Uri($"https://127.0.0.1:{factory.AgentsPort}{path}"), Ct);
            response.StatusCode.Should().Be(HttpStatusCode.NotFound, path);
        }

        using var ui = AgentChannelClient.Create("127.0.0.1", factory.HttpsPort, TlsFingerprintOfUi(factory));
        var act = async () => await ui.Enrollment.EnrollAsync(AgentChannelClient.Request(token.Token), cancellationToken: Ct);
        (await act.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().NotBe(StatusCode.OK);
        (await InTenantAsync(factory, db => db.EnrollmentTokens.SingleAsync(Ct))).ConsumedAt.Should().BeNull();
    }

    [Fact]
    public async Task Secrets_NeverReachTheLogsNorTheAudit()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres, new Dictionary<string, string?>
        {
            ["Logging:LogLevel:Default"] = "Trace",
        });
        factory.StartKestrel();
        var created = await NewTokenAsync(factory, label: "logs");
        var token = created.Token;
        using var client = AgentChannelClient.Create("127.0.0.1", factory.AgentsPort, created.CaFingerprint);
        await client.Enrollment.EnrollAsync(AgentChannelClient.Request(token), cancellationToken: Ct);
        var refused = async () => await client.Enrollment.EnrollAsync(AgentChannelClient.Request(token), cancellationToken: Ct);
        await refused.Should().ThrowAsync<RpcException>();

        var hash = EnrollmentTokenSecret.Hash(token);
        factory.Logs.AllMessages.Should().NotBeEmpty();
        factory.Logs.AllMessages.Should().NotContain(m => m.Contains(token, StringComparison.Ordinal) || m.Contains(hash, StringComparison.OrdinalIgnoreCase));
        (await AuditAsync(factory)).Should().NotContain(e => e.Details != null && (e.Details.Contains(token, StringComparison.Ordinal) || e.Details.Contains(hash, StringComparison.OrdinalIgnoreCase)));
    }

    private static string TlsFingerprintOfUi(ServerFactory factory)
    {
        using var certificate = X509CertificateLoader.LoadCertificateFromFile(Path.Combine(factory.DataDirectory, "tls", "server.crt"));
        return certificate.GetCertHashString(HashAlgorithmName.SHA256);
    }
}

/// <summary><c>/api/v1/enrollment-tokens</c>: administrators only, clear token shown once, hash stored, audit.</summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class EnrollmentTokenApiTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Create_ReturnsTheTokenOnceAndStoresItsHash()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        var admin = await TestUsers.CreateAsync(factory);
        using var api = ApiClient.For(factory);
        await api.SignInAsync(admin);

        using var response = await api.PostAsync("/api/v1/enrollment-tokens", new { label = " VPS stacks " });

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        var token = body.GetProperty("token").GetString()!;
        token.Length.Should().BeGreaterThanOrEqualTo(43, "256 random bits");
        body.GetProperty("label").GetString().Should().Be("VPS stacks");
        body.GetProperty("agentsPort").GetInt32().Should().Be(factory.AgentsPort);
        body.GetProperty("caFingerprint").GetString().Should().MatchRegex("^([0-9A-F]{2}:){31}[0-9A-F]{2}$");
        (body.GetProperty("expiresAt").GetDateTimeOffset() - DateTimeOffset.UtcNow).Should().BeCloseTo(TimeSpan.FromMinutes(60), TimeSpan.FromMinutes(1));

        await using var scope = TestTenants.Scope(factory);
        var stored = await scope.ServiceProvider.GetRequiredService<BackupHubDbContext>().EnrollmentTokens.SingleAsync(Ct);
        stored.TokenHash.Should().Be(EnrollmentTokenSecret.Hash(token)).And.NotContain(token);
        stored.CreatedBy.Should().Be(admin.Id);
        stored.TenantId.Should().Be(Tenant.DefaultId);

        var audit = await scope.ServiceProvider.GetRequiredService<BackupHubDbContext>().AuditEntries
            .SingleAsync(e => e.Action == AuditAction.EnrollmentTokenCreated, Ct);
        audit.UserId.Should().Be(admin.Id);
        audit.Target.Should().Be("VPS stacks");
        audit.Details.Should().NotContain(token);
    }

    [Fact]
    public async Task List_NeverExposesTokensNorHashes()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        var admin = await TestUsers.CreateAsync(factory);
        using var api = ApiClient.For(factory);
        await api.SignInAsync(admin);
        using var created = await api.PostAsync("/api/v1/enrollment-tokens", new { label = "one" });
        var token = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("token").GetString()!;

        using var list = await api.GetAsync("/api/v1/enrollment-tokens");

        list.StatusCode.Should().Be(HttpStatusCode.OK);
        var raw = await list.Content.ReadAsStringAsync(Ct);
        raw.Should().NotContain(token).And.NotContain(EnrollmentTokenSecret.Hash(token)).And.NotContainEquivalentOf("hash");
        var items = JsonSerializer.Deserialize<JsonElement>(raw);
        items.GetArrayLength().Should().Be(1);
        items[0].GetProperty("label").GetString().Should().Be("one");
        items[0].GetProperty("state").GetString().Should().Be("Usable");
        items[0].GetProperty("createdByName").GetString().Should().Be(admin.UserName);
    }

    [Fact]
    public async Task Endpoints_AreForAdministratorsOnly()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        var viewer = await TestUsers.CreateAsync(factory, Roles.Viewer);
        using var anonymous = ApiClient.For(factory);
        using var asViewer = ApiClient.For(factory);
        await asViewer.SignInAsync(viewer);

        using (var post = await anonymous.PostAsync("/api/v1/enrollment-tokens", new { label = "x" }))
        using (var get = await anonymous.GetAsync("/api/v1/enrollment-tokens"))
        {
            post.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            get.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        using (var post = await asViewer.PostAsync("/api/v1/enrollment-tokens", new { label = "x" }))
        using (var get = await asViewer.GetAsync("/api/v1/enrollment-tokens"))
        {
            post.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            get.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
    }

    [Fact]
    public async Task Create_RefusesATooLongLabel()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        var admin = await TestUsers.CreateAsync(factory);
        using var api = ApiClient.For(factory);
        await api.SignInAsync(admin);

        using var response = await api.PostAsync("/api/v1/enrollment-tokens", new { label = new string('x', EnrollmentToken.LabelMaxLength + 1) });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
}
