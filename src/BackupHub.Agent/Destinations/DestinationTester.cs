using BackupHub.Agent.Configuration;
using BackupHub.Agent.Processes;
using BackupHub.Agent.Tools;
using BackupHub.Contracts.V1;
using Grpc.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BackupHub.Agent.Destinations;

/// <summary>
/// <c>TestDestination</c>: fetches the destination's secrets from the server (they never travel on the stream, S5),
/// then runs <c>rclone lsd</c> on the root of the remote. One test at a time; rclone is killed after
/// <see cref="DefaultRcloneTimeout"/>, before the server stops waiting.
/// </summary>
public sealed partial class DestinationTester(
    IOptions<AgentOptions> options,
    ToolVersionDetector tools,
    ILogger<DestinationTester> logger) : IDisposable
{
    /// <summary>Shorter than the server's <c>DestinationTestTimeout</c> (60 s by default, 50 s at least).</summary>
    public static readonly TimeSpan DefaultRcloneTimeout = TimeSpan.FromSeconds(45);

    /// <summary>Longest message sent back to the server.</summary>
    public const int MaxMessageLength = 512;

    private readonly SemaphoreSlim _single = new(1, 1);

    /// <summary><see cref="DefaultRcloneTimeout"/>; shorter in tests.</summary>
    public TimeSpan RcloneTimeout { get; init; } = DefaultRcloneTimeout;

    /// <summary>Fills <paramref name="response"/>: <c>OK</c> with an <c>Ack</c>, <c>ERROR_DESTINATION</c>, or another error.</summary>
    public async Task TestAsync(CommandResponse response, Guid destinationId, IDestinationSecretsClient secretsClient, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(secretsClient);
        if (!await _single.WaitAsync(0, cancellationToken))
        {
            Fail(response, ResponseStatus.ErrorBusy, "A destination test is already running.");
            return;
        }

        try
        {
            await RunAsync(response, destinationId, secretsClient, cancellationToken);
        }
        finally
        {
            _single.Release();
        }
    }

    public void Dispose() => _single.Dispose();

    /// <summary>
    /// The child's whole environment: the rclone remote, a private temporary directory, and only the proxy and
    /// certificate variables of the service (plus, under Windows, what its network stack needs).
    /// </summary>
    public static Dictionary<string, string> BuildEnvironment(RcloneSecrets secrets, string temporaryDirectory)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in InheritedVariables())
        {
            if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } value)
            {
                environment[name] = value;
            }
        }

        environment["TMPDIR"] = temporaryDirectory;
        environment["TEMP"] = temporaryDirectory;
        environment["TMP"] = temporaryDirectory;
        foreach (var (name, value) in secrets.Environment)
        {
            environment[name] = value;
        }

        return environment;
    }

    /// <summary>The command line: the remote and fixed options only, never a secret.</summary>
    public static List<string> BuildArguments(RcloneSecrets secrets, string cacheDirectory)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        return
        [
            "lsd",
            secrets.Remote,
            // In memory only: a refreshed token is never written to the disk (PHASE-04).
            "--config", OperatingSystem.IsWindows() ? "NUL" : "/dev/null",
            "--cache-dir", cacheDirectory,
            "--retries", "1",
            "--low-level-retries", "1",
        ];
    }

    /// <summary>The last non-empty line of rclone's error output, secrets masked, bounded; null when there is none.</summary>
    public static string? Summarize(string standardError, RcloneSecrets secrets)
    {
        ArgumentNullException.ThrowIfNull(standardError);
        ArgumentNullException.ThrowIfNull(secrets);
        var line = standardError.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0);
        if (line is null)
        {
            return null;
        }

        var masked = new string([.. secrets.Mask(line).Select(c => char.IsControl(c) ? ' ' : c)]);
        return masked.Length <= MaxMessageLength ? masked : masked[..(MaxMessageLength - 1)] + "…";
    }

    /// <summary>The only variables of the service a child process gets: proxies, certificates and, under Windows, the system folder.</summary>
    public static string[] InheritedVariables()
    {
        string[] network = ["HTTPS_PROXY", "https_proxy", "HTTP_PROXY", "http_proxy", "NO_PROXY", "no_proxy", "SSL_CERT_FILE", "SSL_CERT_DIR"];
        return OperatingSystem.IsWindows() ? [.. network, "SystemRoot", "windir"] : network;
    }

    private async Task RunAsync(CommandResponse response, Guid destinationId, IDestinationSecretsClient secretsClient, CancellationToken cancellationToken)
    {
        var rclone = tools.PathOf(AgentTool.Rclone);
        if (!File.Exists(rclone))
        {
            LogRcloneMissing(logger, rclone);
            Fail(response, ResponseStatus.ErrorInternal, "rclone is not installed next to the agent.");
            return;
        }

        RcloneSecrets? secrets;
        try
        {
            secrets = RcloneSecrets.TryCreate(await secretsClient.GetAsync(destinationId.ToString(), response.CorrelationId, cancellationToken));
        }
        catch (RpcException e) when (!cancellationToken.IsCancellationRequested)
        {
            LogSecretsRefused(logger, destinationId, e.StatusCode);
            Fail(response, ResponseStatus.ErrorInternal, $"The server did not hand over the destination secrets ({e.StatusCode}).");
            return;
        }

        if (secrets is null)
        {
            LogSecretsInvalid(logger, destinationId);
            Fail(response, ResponseStatus.ErrorInternal, "The server sent a destination configuration the agent does not accept.");
            return;
        }

        var temporary = Path.Combine(options.Value.DataDirectory, "tmp");
        var cache = Path.Combine(temporary, "rclone-cache");
        Directory.CreateDirectory(cache);
        var start = new ChildProcessStart(rclone, BuildArguments(secrets, cache), BuildEnvironment(secrets, temporary), RcloneTimeout);
        ChildProcessResult result;
        try
        {
            result = await ChildProcessRunner.RunAsync(start, cancellationToken);
        }
        catch (ChildProcessStartException e)
        {
            LogRcloneFailedToStart(logger, e.InnerException?.Message ?? e.Message);
            Fail(response, ResponseStatus.ErrorInternal, "rclone could not be started.");
            return;
        }

        if (result.TimedOut)
        {
            LogTestFinished(logger, destinationId, "timeout");
            Fail(response, ResponseStatus.ErrorDestination, $"rclone did not finish within {RcloneTimeout.TotalSeconds:0} s.");
            return;
        }

        if (result.ExitCode != 0)
        {
            LogTestFailed(logger, destinationId, result.ExitCode);
            Fail(response, ResponseStatus.ErrorDestination, Summarize(result.StandardError, secrets) ?? $"rclone failed with exit code {result.ExitCode}.");
            return;
        }

        LogTestFinished(logger, destinationId, "success");
        response.Status = ResponseStatus.Ok;
        response.Ack = new Ack();
    }

    private static void Fail(CommandResponse response, ResponseStatus status, string message)
    {
        response.ClearResult();
        response.Status = status;
        response.Message = message;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Destination test refused: rclone not found at {Path}")]
    private static partial void LogRcloneMissing(ILogger logger, string path);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Destination {DestinationId}: the server refused the secrets ({StatusCode})")]
    private static partial void LogSecretsRefused(ILogger logger, Guid destinationId, StatusCode statusCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Destination {DestinationId}: the configuration received was refused")]
    private static partial void LogSecretsInvalid(ILogger logger, Guid destinationId);

    [LoggerMessage(Level = LogLevel.Error, Message = "rclone could not be started: {Reason}")]
    private static partial void LogRcloneFailedToStart(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Destination {DestinationId} tested: {Outcome}")]
    private static partial void LogTestFinished(ILogger logger, Guid destinationId, string outcome);

    [LoggerMessage(Level = LogLevel.Information, Message = "Destination {DestinationId} tested: rclone exit code {ExitCode}")]
    private static partial void LogTestFailed(ILogger logger, Guid destinationId, int exitCode);
}
