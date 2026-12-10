using System.Globalization;
using System.Text;
using BackupHub.Agent.Configuration;
using BackupHub.Agent.Destinations;
using BackupHub.Agent.Processes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BackupHub.Agent.Jobs;

/// <summary>When a hook runs in a run (PHASE-05, "Hooks").</summary>
public enum HookStage
{
    Pre,
    Post,
}

/// <summary>The hooks of one run, as the job names them; empty names mean none.</summary>
public sealed record HookPlan(string PreHook, string PostHook, bool ContinueOnPreHookFailure)
{
    public static readonly HookPlan None = new(string.Empty, string.Empty, false);

    public bool IsEmpty => PreHook.Length == 0 && PostHook.Length == 0;
}

/// <param name="Message">Why it failed, for the server: the hook's name, its exit and the end of its output, bounded; null on success.</param>
public sealed record HookResult(bool Succeeded, string? Message)
{
    public static readonly HookResult Success = new(true, null);
}

/// <summary>
/// Runs a hook declared in the local <c>agent.json</c> (SECURITY.md S4): the job only names it, the command and its
/// timeout are the machine's. The executable is started without a shell and without arguments; its environment is
/// built from scratch (S5): the variables every child gets, a fixed <c>PATH</c> of the system folders and
/// <c>BACKUPHUB_JOB_ID</c>, <c>BACKUPHUB_RUN_ID</c> and, for a post-hook, <c>BACKUPHUB_RUN_STATUS</c>. No secret of the
/// job is given to a hook. The end of its output goes to the agent's log and, on failure, to the run's message.
/// </summary>
public sealed partial class HookRunner(IOptions<AgentOptions> options, ILogger<HookRunner> logger)
{
    /// <summary>The message of a run is stored up to this length by the server (<c>JobRun.MessageMaxLength</c>).</summary>
    public const int MaxMessageLength = 1024;

    /// <summary>How much of the hook's output the agent writes to its own log: all that is kept of it.</summary>
    public const int MaxLoggedOutput = ChildProcessRunner.MaxOutputLength;

    /// <summary>On cancellation, how long a hook has after <c>SIGINT</c> before it is killed (not under Windows).</summary>
    public TimeSpan StopGracePeriod { get; init; } = BackupExecutor.DefaultStopGracePeriod;

    public const string JobIdVariable = "BACKUPHUB_JOB_ID";

    public const string RunIdVariable = "BACKUPHUB_RUN_ID";

    public const string RunStatusVariable = "BACKUPHUB_RUN_STATUS";

    /// <summary>The <c>PATH</c> of a hook under Linux and macOS: the system folders, never the service's own.</summary>
    public const string UnixPath = "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin";

    /// <summary>The values of <see cref="RunStatusVariable"/>.</summary>
    public static class RunStatus
    {
        public const string Succeeded = "succeeded";
        public const string Failed = "failed";
        public const string Cancelled = "cancelled";
    }

    /// <param name="runStatus">For a post-hook, one of <see cref="RunStatus"/>; null for a pre-hook.</param>
    /// <exception cref="OperationCanceledException">Cancelled: the hook was stopped.</exception>
    public async Task<HookResult> RunAsync(HookStage stage, string name, Guid jobId, Guid runId, string? runStatus, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(name);
        var label = stage == HookStage.Pre ? "Pre-hook" : "Post-hook";
        if (!AgentOptionsValidator.IsValidHookName(name) || !options.Value.Hooks.TryGetValue(name, out var hook))
        {
            // A name that is not even valid is never echoed: it is text from the server.
            var shown = AgentOptionsValidator.IsValidHookName(name) ? $"'{name}'" : "(invalid name)";
            LogUnknown(logger, jobId, runId, stage);
            return new HookResult(false, $"{label} {shown} is not declared in agent.json on this machine.");
        }

        var start = new ChildProcessStart(
            hook.Command,
            [],
            BuildEnvironment(jobId, runId, runStatus),
            TimeSpan.FromSeconds(hook.TimeoutSeconds),
            GracefulStop: StopGracePeriod);
        ChildProcessResult result;
        try
        {
            LogStarting(logger, name, jobId, runId, stage);
            result = await ChildProcessRunner.RunAsync(start, cancellationToken);
        }
        catch (ChildProcessStartException e)
        {
            LogStartFailed(logger, name, jobId, runId, e.InnerException?.Message ?? e.Message);
            return new HookResult(false, $"{label} '{name}' could not be started.");
        }

        if (!result.TimedOut && result.ExitCode == 0)
        {
            if (logger.IsEnabled(LogLevel.Information))
            {
                var logged = Tail(result.StandardOutput, MaxLoggedOutput);
                LogSucceeded(logger, name, runId, logged);
            }

            return HookResult.Success;
        }

        var output = Tail(result.StandardError.Trim().Length > 0 ? result.StandardError : result.StandardOutput, MaxLoggedOutput);
        LogFailed(logger, name, runId, result.TimedOut ? -1 : result.ExitCode, output);
        var head = result.TimedOut
            ? $"{label} '{name}' did not finish within {hook.TimeoutSeconds.ToString(CultureInfo.InvariantCulture)} s."
            : $"{label} '{name}' failed with exit code {result.ExitCode.ToString(CultureInfo.InvariantCulture)}.";
        return new HookResult(false, Compose(head, output));
    }

    /// <summary>
    /// The whole environment of a hook: the variables every child gets (proxies, certificates, <c>SystemRoot</c>), a
    /// fixed <c>PATH</c> and the run's identifiers. Nothing else of the service, no secret.
    /// </summary>
    public static Dictionary<string, string> BuildEnvironment(Guid jobId, Guid runId, string? runStatus)
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var variable in DestinationTester.InheritedVariables())
        {
            if (Environment.GetEnvironmentVariable(variable) is { Length: > 0 } value)
            {
                environment[variable] = value;
            }
        }

        environment["PATH"] = OperatingSystem.IsWindows() ? WindowsPath() : UnixPath;
        environment[JobIdVariable] = jobId.ToString("D");
        environment[RunIdVariable] = runId.ToString("D");
        if (runStatus is not null)
        {
            environment[RunStatusVariable] = runStatus;
        }

        return environment;
    }

    /// <summary>"<paramref name="head"/> Output: ..." with as much of the end of the output as fits in <see cref="MaxMessageLength"/>.</summary>
    public static string Compose(string head, string output)
    {
        ArgumentNullException.ThrowIfNull(head);
        ArgumentNullException.ThrowIfNull(output);
        var clean = Clean(output);
        if (clean.Length == 0)
        {
            return Bound(head);
        }

        const string Marker = " Output: ";
        var room = MaxMessageLength - head.Length - Marker.Length;
        if (room <= 1)
        {
            return Bound(head);
        }

        return head + Marker + (clean.Length <= room ? clean : "…" + clean[^(room - 1)..]);
    }

    private static string Bound(string text) => text.Length <= MaxMessageLength ? text : text[..(MaxMessageLength - 1)] + "…";

    /// <summary>Lines kept, other control characters (and NUL, refused by PostgreSQL) replaced by a space, edges trimmed.</summary>
    private static string Clean(string output)
    {
        var builder = new StringBuilder(output.Length);
        foreach (var c in output)
        {
            builder.Append(c == '\n' || !char.IsControl(c) ? c : ' ');
        }

        return builder.ToString().Trim();
    }

    private static string Tail(string text, int length) => text.Length <= length ? text : text[^length..];

    private static string WindowsPath()
    {
        var system = Environment.GetEnvironmentVariable("SystemRoot") is { Length: > 0 } root ? root : @"C:\Windows";
        return string.Join(';', Path.Combine(system, "System32"), system, Path.Combine(system, "System32", "Wbem"),
            Path.Combine(system, "System32", "WindowsPowerShell", "v1.0"));
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {JobId}, run {RunId}: {Stage} hook is not declared in agent.json")]
    private static partial void LogUnknown(ILogger logger, Guid jobId, Guid runId, HookStage stage);

    [LoggerMessage(Level = LogLevel.Information, Message = "Hook {Hook} ({Stage}) starting for job {JobId}, run {RunId}")]
    private static partial void LogStarting(ILogger logger, string hook, Guid jobId, Guid runId, HookStage stage);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Hook {Hook} of job {JobId}, run {RunId} could not be started: {Reason}")]
    private static partial void LogStartFailed(ILogger logger, string hook, Guid jobId, Guid runId, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Hook {Hook} of run {RunId} succeeded. Output: {Output}")]
    private static partial void LogSucceeded(ILogger logger, string hook, Guid runId, string output);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Hook {Hook} of run {RunId} failed (exit code {ExitCode}, -1 for a timeout). Output: {Output}")]
    private static partial void LogFailed(ILogger logger, string hook, Guid runId, int exitCode, string output);
}
