using BackupHub.Agent.Configuration;
using BackupHub.Agent.Destinations;
using BackupHub.Agent.Tools;
using BackupHub.Contracts.V1;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BackupHub.Agent.Tests.Destinations;

/// <summary>
/// Phase 04, sub-step 04a-2: <c>TestDestination</c> on the agent, with a fake rclone. The secrets come from
/// <c>GetDestinationSecrets</c>, go to rclone's environment only, never to its arguments, the logs or the answer.
/// </summary>
public sealed class DestinationTesterTests : IDisposable
{
    private static readonly Guid DestinationId = Guid.Parse("0193c6a4-0000-7000-8000-000000000001");

    private readonly string _directory = Directory.CreateTempSubdirectory("bh-dest-").FullName;
    private readonly ListLogger<DestinationTester> _logs = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string ArgsFile => Path.Combine(_directory, "args");

    private string EnvFile => Path.Combine(_directory, "env");

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    /// <summary>A fake rclone recording its arguments and environment, then running <paramref name="then"/>.</summary>
    private string FakeRclone(string then = "exit 0") =>
        FakeTool.Script(_directory, "rclone", $"""
            printf '%s\n' "$@" > '{ArgsFile}'
            export -p > '{EnvFile}'
            {then}
            """);

    private DestinationTester Tester(string? rclonePath = null, TimeSpan? timeout = null)
    {
        var options = Options.Create(new AgentOptions
        {
            DataDirectory = Path.Combine(_directory, "data"),
            RclonePath = rclonePath ?? Path.Combine(_directory, "rclone"),
        });
        return new DestinationTester(options, new ToolVersionDetector(options, NullLogger<ToolVersionDetector>.Instance), _logs)
        {
            RcloneTimeout = timeout ?? DestinationTester.DefaultRcloneTimeout,
        };
    }

    private static async Task<CommandResponse> Run(DestinationTester tester, IDestinationSecretsClient? secrets = null)
    {
        var response = new CommandResponse { CorrelationId = "req-1" };
        await tester.TestAsync(response, DestinationId, secrets ?? new FakeSecrets(), Ct);
        return response;
    }

    [Fact]
    public async Task Success_IsAnAck_AndRcloneGetsTheSecretsInItsEnvironmentOnly()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        using var tester = Tester(FakeRclone());
        var secrets = new FakeSecrets();

        var response = await Run(tester, secrets);

        response.Status.Should().Be(ResponseStatus.Ok);
        response.ResultCase.Should().Be(CommandResponse.ResultOneofCase.Ack);
        secrets.Calls.Should().Equal(($"{DestinationId:D}", "req-1"));

        var arguments = await File.ReadAllLinesAsync(ArgsFile, Ct);
        arguments.Should().StartWith(["lsd", "bhgdrive:", "--config", "/dev/null"]);
        string.Join('\n', arguments).Should().NotContainAny(RcloneSecretsTests.ClientSecret, RcloneSecretsTests.AccessToken, RcloneSecretsTests.RefreshToken);

        var environment = await File.ReadAllTextAsync(EnvFile, Ct);
        FakeTool.ExportedNames(environment).Where(n => !n.StartsWith("RCLONE_CONFIG_BHGDRIVE_", StringComparison.Ordinal))
            .Should().BeSubsetOf(["PWD", "TMPDIR", "TEMP", "TMP", "HTTPS_PROXY", "https_proxy", "HTTP_PROXY", "http_proxy", "NO_PROXY", "no_proxy", "SSL_CERT_FILE", "SSL_CERT_DIR"]);
        environment.Should().Contain(RcloneSecretsTests.ClientSecret).And.NotContain("export HOME=").And.NotContain("export PATH=");
        _logs.Messages.Should().NotContain(m => m.Contains(RcloneSecretsTests.ClientSecret) || m.Contains(RcloneSecretsTests.AccessToken));
    }

    [Fact]
    public async Task AFailure_IsADestinationError_WithTheLastLineOfRcloneMasked()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        using var tester = Tester(FakeRclone($"""
            echo "2026/12/10 10:00:00 NOTICE: something" >&2
            echo "Failed to lsd: couldn't fetch token: invalid_grant for {RcloneSecretsTests.AccessToken} with {RcloneSecretsTests.ClientSecret}" >&2
            echo "" >&2
            exit 1
            """));

        var response = await Run(tester);

        response.Status.Should().Be(ResponseStatus.ErrorDestination);
        response.ResultCase.Should().Be(CommandResponse.ResultOneofCase.None);
        response.Message.Should().Be("Failed to lsd: couldn't fetch token: invalid_grant for *** with ***");
    }

    [Fact]
    public async Task AFailureWithoutOutput_GivesTheExitCode()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        using var tester = Tester(FakeRclone("exit 7"));

        var response = await Run(tester);

        response.Status.Should().Be(ResponseStatus.ErrorDestination);
        response.Message.Should().Be("rclone failed with exit code 7.");
    }

    [Fact]
    public async Task AHangingRclone_IsStopped_AndReportedAsADestinationError()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        using var tester = Tester(FakeRclone("/bin/sleep 60"), TimeSpan.FromSeconds(1));

        var response = await Run(tester);

        response.Status.Should().Be(ResponseStatus.ErrorDestination);
        response.Message.Should().Contain("did not finish");
    }

    [Fact]
    public async Task ALongMessage_IsBounded()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        using var tester = Tester(FakeRclone($"echo '{new string('x', 2000)}' >&2; exit 1"));

        var response = await Run(tester);

        response.Message.Length.Should().Be(DestinationTester.MaxMessageLength);
    }

    [Fact]
    public async Task AConfigurationTheAgentRefuses_NeverRunsRclone()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        using var tester = Tester(FakeRclone());
        var response = RcloneSecretsTests.Valid();
        response.RcloneEnv["LD_PRELOAD"] = "/tmp/evil.so";

        var result = await Run(tester, new FakeSecrets(response));

        result.Status.Should().Be(ResponseStatus.ErrorInternal);
        File.Exists(ArgsFile).Should().BeFalse();
    }

    [Fact]
    public async Task SecretsRefusedByTheServer_NeverRunRclone()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        using var tester = Tester(FakeRclone());

        var result = await Run(tester, new FakeSecrets(error: new RpcException(new Status(StatusCode.PermissionDenied, "No."))));

        result.Status.Should().Be(ResponseStatus.ErrorInternal);
        result.Message.Should().Contain("PermissionDenied");
        File.Exists(ArgsFile).Should().BeFalse();
    }

    [Fact]
    public async Task AMissingRclone_IsReported_WithoutAskingForTheSecrets()
    {
        using var tester = Tester(Path.Combine(_directory, "missing-rclone"));
        var secrets = new FakeSecrets();

        var response = await Run(tester, secrets);

        response.Status.Should().Be(ResponseStatus.ErrorInternal);
        response.Message.Should().Contain("rclone");
        secrets.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task ASecondTestAtTheSameTime_IsBusy()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Shell scripts stand for the binaries.");
        using var tester = Tester(FakeRclone("/bin/sleep 5"));
        var first = Run(tester);
        // rclone started (it writes its arguments first): the first test holds the place, whatever the machine's load.
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!File.Exists(ArgsFile))
        {
            DateTime.UtcNow.Should().BeBefore(deadline, "the first test should start rclone within 10 s");
            await Task.Delay(20, Ct);
        }

        var second = await Run(tester);

        second.Status.Should().Be(ResponseStatus.ErrorBusy);
        (await first).Status.Should().Be(ResponseStatus.Ok);
    }

    [Fact]
    public void Summarize_StripsControlCharacters()
    {
        var secrets = RcloneSecrets.TryCreate(RcloneSecretsTests.Valid())!;

        DestinationTester.Summarize("first\nbad\u001b[31m red\r\n\n", secrets).Should().Be("bad [31m red");
        DestinationTester.Summarize("\n \n", secrets).Should().BeNull();
    }

    private sealed class FakeSecrets(GetDestinationSecretsResponse? response = null, RpcException? error = null) : IDestinationSecretsClient
    {
        public List<(string DestinationId, string CorrelationId)> Calls { get; } = [];

        public Task<GetDestinationSecretsResponse> GetAsync(string destinationId, string correlationId, CancellationToken cancellationToken)
        {
            Calls.Add((destinationId, correlationId));
            return error is null ? Task.FromResult(response ?? RcloneSecretsTests.Valid()) : Task.FromException<GetDestinationSecretsResponse>(error);
        }
    }
}
