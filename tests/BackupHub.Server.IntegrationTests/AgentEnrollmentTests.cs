using System.Security.Cryptography;
using BackupHub.Agent.Configuration;
using BackupHub.Agent.Enrollment;
using BackupHub.Agent.Identity;
using BackupHub.Application.Agents;
using BackupHub.Domain.Agents;
using BackupHub.Infrastructure.Persistence;
using BackupHub.Server.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BackupHub.Server.IntegrationTests;

/// <summary>
/// Phase 02, sub-step 02a-2: the real agent enrols against the real server. The CA fingerprint is checked before the
/// token is sent; the identity is stored protected; the token reaches no log, of the server or of the agent.
/// </summary>
[Trait(Traits.Category, Traits.RequiresDocker)]
public sealed class AgentEnrollmentTests(PostgresFixture postgres) : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _agentData = Directory.CreateTempSubdirectory("bh-agent-").FullName;
    private readonly TestLogSink _agentLogs = new();
    private ILoggerFactory? _loggerFactory;

    public void Dispose() => _loggerFactory?.Dispose();

    private static async Task<CreatedEnrollmentToken> NewTokenAsync(ServerFactory factory)
    {
        await using var scope = TestTenants.Scope(factory);
        return await scope.ServiceProvider.GetRequiredService<IEnrollmentTokens>().CreateAsync("agent", Guid.NewGuid(), Ct);
    }

    private static async Task<EnrollmentToken> StoredTokenAsync(ServerFactory factory, Guid id)
    {
        await using var scope = TestTenants.Scope(factory);
        return await scope.ServiceProvider.GetRequiredService<BackupHubDbContext>().EnrollmentTokens.AsNoTracking().SingleAsync(t => t.Id == id, Ct);
    }

    private AgentEnroller Enroller(string host, int port, string caFingerprint)
    {
        var options = new AgentOptions
        {
            ServerUrl = new Uri($"https://{host}:{port}"),
            CaFingerprint = caFingerprint,
            DataDirectory = _agentData,
        };
        new AgentOptionsValidator().Validate(null, options).Succeeded.Should().BeTrue();
        _loggerFactory ??= LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(_agentLogs));
        return new AgentEnroller(Options.Create(options), _loggerFactory.CreateLogger<AgentEnroller>());
    }

    [Fact]
    public async Task Agent_EnrolsByIpAndStoresItsIdentity()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres, new Dictionary<string, string?>
        {
            ["BackupHub:Agents:SubjectAltNames"] = "127.0.0.1",
        });
        factory.StartKestrel();
        var token = await NewTokenAsync(factory);

        var agentId = await Enroller("127.0.0.1", factory.AgentsPort, token.CaFingerprint).EnrollAsync(token.Token, Ct);

        using var identity = new AgentIdentityStore(_agentData).Load();
        identity.Should().NotBeNull();
        identity!.AgentId.Should().Be(agentId);
        identity.Certificate.HasPrivateKey.Should().BeTrue();
        identity.Ca.GetCertHash(HashAlgorithmName.SHA256).Should().Equal(BackupHub.Contracts.AgentChannelTrust.ParseFingerprint(token.CaFingerprint));
        (await StoredTokenAsync(factory, token.Id)).ConsumedByAgentId.Should().Be(agentId);
        await using var scope = TestTenants.Scope(factory);
        var agent = await scope.ServiceProvider.GetRequiredService<BackupHubDbContext>().Agents.SingleAsync(Ct);
        agent.Id.Should().Be(agentId);
        agent.Os.Should().BeOneOf("linux", "windows");
    }

    [Fact]
    public async Task Agent_WrongCaFingerprint_RefusesTheServerAndKeepsItsToken()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        factory.StartKestrel();
        var token = await NewTokenAsync(factory);
        var wrong = Convert.ToHexString(SHA256.HashData("another CA"u8));

        var enroll = async () => await Enroller("127.0.0.1", factory.AgentsPort, wrong).EnrollAsync(token.Token, Ct);

        (await enroll.Should().ThrowAsync<EnrollmentException>()).Which.Failure.Should().Be(EnrollmentFailure.ServerNotTrusted);
        (await StoredTokenAsync(factory, token.Id)).ConsumedAt.Should().BeNull("the token was never sent");
        new AgentIdentityStore(_agentData).IsEnrolled.Should().BeFalse();
    }

    [Fact]
    public async Task Agent_AddressNotInTheServerCertificate_IsRefused()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres, new Dictionary<string, string?>
        {
            ["BackupHub:Agents:SubjectAltNames"] = "backup.example.test",
        });
        factory.StartKestrel();
        var token = await NewTokenAsync(factory);

        var enroll = async () => await Enroller("127.0.0.1", factory.AgentsPort, token.CaFingerprint).EnrollAsync(token.Token, Ct);

        (await enroll.Should().ThrowAsync<EnrollmentException>()).Which.Failure.Should().Be(EnrollmentFailure.ServerNotTrusted);
        (await StoredTokenAsync(factory, token.Id)).ConsumedAt.Should().BeNull();
    }

    [Fact]
    public async Task Agent_RefusedToken_IsReportedAndNothingIsStored()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        factory.StartKestrel();
        var token = await NewTokenAsync(factory);

        var enroll = async () => await Enroller("127.0.0.1", factory.AgentsPort, token.CaFingerprint).EnrollAsync(EnrollmentTokenSecret.Generate(), Ct);

        (await enroll.Should().ThrowAsync<EnrollmentException>()).Which.Failure.Should().Be(EnrollmentFailure.TokenRefused);
        Directory.Exists(Path.Combine(_agentData, AgentIdentityStore.DirectoryName)).Should().BeFalse();
    }

    [Fact]
    public async Task Agent_AlreadyEnrolled_DoesNotEnrolAgain()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres);
        factory.StartKestrel();
        var first = await NewTokenAsync(factory);
        var second = await NewTokenAsync(factory);
        await Enroller("127.0.0.1", factory.AgentsPort, first.CaFingerprint).EnrollAsync(first.Token, Ct);

        var again = async () => await Enroller("127.0.0.1", factory.AgentsPort, second.CaFingerprint).EnrollAsync(second.Token, Ct);

        (await again.Should().ThrowAsync<EnrollmentException>()).Which.Failure.Should().Be(EnrollmentFailure.AlreadyEnrolled);
        (await StoredTokenAsync(factory, second.Id)).ConsumedAt.Should().BeNull();
    }

    [Fact]
    public async Task Token_NeverReachesTheLogsOfTheAgentNorOfTheServer()
    {
        await using var factory = await ServerFactory.CreateAsync(postgres, new Dictionary<string, string?>
        {
            ["Logging:LogLevel:Default"] = "Trace",
        });
        factory.StartKestrel();
        var token = await NewTokenAsync(factory);
        var refused = EnrollmentTokenSecret.Generate();

        var refusal = async () => await Enroller("127.0.0.1", factory.AgentsPort, token.CaFingerprint).EnrollAsync(refused, Ct);
        await refusal.Should().ThrowAsync<EnrollmentException>();
        await Enroller("127.0.0.1", factory.AgentsPort, token.CaFingerprint).EnrollAsync(token.Token, Ct);

        _agentLogs.AllMessages.Should().Contain(m => m.Contains("enrolled", StringComparison.OrdinalIgnoreCase));
        foreach (var secret in new[] { token.Token, refused })
        {
            _agentLogs.AllMessages.Should().NotContain(m => m.Contains(secret, StringComparison.Ordinal));
            factory.Logs.AllMessages.Should().NotContain(m => m.Contains(secret, StringComparison.Ordinal));
        }

        var keyFile = File.ReadAllText(Path.Combine(_agentData, AgentIdentityStore.DirectoryName, AgentIdentityStore.KeyFileName));
        foreach (var identityFile in Directory.GetFiles(Path.Combine(_agentData, AgentIdentityStore.DirectoryName)))
        {
            File.ReadAllText(identityFile).Should().NotContain(token.Token, "the token is never stored");
        }

        _agentLogs.AllMessages.Should().NotContain(m => m.Contains(keyFile.Trim(), StringComparison.Ordinal));
    }
}
