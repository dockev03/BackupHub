using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace BackupHub.Agent.Processes;

/// <summary>
/// A tool run by the agent (restic, rclone). The environment is the whole environment of the child: nothing is
/// inherited from the service (SECURITY.md S5). Secrets go there, never in <see cref="Arguments"/> (visible in <c>ps</c>).
/// </summary>
/// <param name="Timeout"><see cref="System.Threading.Timeout.InfiniteTimeSpan"/> for none: only cancellation stops the process.</param>
/// <param name="OnOutputLine">
/// Called with each line of the standard output as it comes (without its line break, cut to
/// <see cref="ChildProcessRunner.MaxLineLength"/> characters), on the reading task: keep it short.
/// </param>
/// <param name="GracefulStop">
/// On cancellation, outside Windows: <c>SIGINT</c> first, so that the tool can clean up (restic removes its lock),
/// then the whole tree is killed after this delay. Null, or under Windows: killed at once. A timeout always kills at once.
/// </param>
public sealed record ChildProcessStart(
    string ExecutablePath,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string> Environment,
    TimeSpan Timeout,
    Action<string>? OnOutputLine = null,
    TimeSpan? GracefulStop = null)
{
    /// <summary>Never shows the environment: it holds secrets.</summary>
    public sealed override string ToString() => $"ChildProcessStart {{ ExecutablePath = {ExecutablePath}, *** }}";
}

/// <param name="StandardOutput">The last <see cref="ChildProcessRunner.MaxOutputLength"/> characters at most.</param>
/// <param name="StandardError">The last <see cref="ChildProcessRunner.MaxOutputLength"/> characters at most.</param>
/// <param name="TimedOut">The process was killed after <see cref="ChildProcessStart.Timeout"/>; <c>ExitCode</c> is then meaningless.</param>
public sealed record ChildProcessResult(int ExitCode, string StandardOutput, string StandardError, bool TimedOut);

/// <summary>The binary could not be started (missing, not executable).</summary>
public sealed class ChildProcessStartException(string message, Exception innerException) : Exception(message, innerException);

/// <summary>
/// Runs a child process without a shell: the executable is started directly, each argument passed as is (no quoting,
/// no expansion). Standard input is closed, both outputs are read to the end and bounded, and the whole process tree
/// is killed on timeout or cancellation (after an interruption signal when <see cref="ChildProcessStart.GracefulStop"/> says so).
/// </summary>
public static class ChildProcessRunner
{
    /// <summary>Characters kept from each output: the end of it, where tools print their conclusion.</summary>
    public const int MaxOutputLength = 64 * 1024;

    /// <summary>Longest line handed to <see cref="ChildProcessStart.OnOutputLine"/>; the rest of a longer line is dropped.</summary>
    public const int MaxLineLength = 64 * 1024;

    /// <exception cref="ChildProcessStartException">The executable could not be started.</exception>
    /// <exception cref="OperationCanceledException">Cancelled: the process was killed.</exception>
    public static async Task<ChildProcessResult> RunAsync(ChildProcessStart start, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(start);
        ArgumentException.ThrowIfNullOrEmpty(start.ExecutablePath);
        var startInfo = new ProcessStartInfo(start.ExecutablePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in start.Arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        // The child environment starts empty: the service's variables (and whatever they hold) are not passed on.
        startInfo.Environment.Clear();
        foreach (var (name, value) in start.Environment)
        {
            startInfo.Environment[name] = value;
        }

        using var process = new Process { StartInfo = startInfo };
        try
        {
            process.Start();
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or IOException)
        {
            throw new ChildProcessStartException($"{Path.GetFileName(start.ExecutablePath)} could not be started.", e);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(start.Timeout);
        using var killLater = new CancellationTokenSource();
        await using var delayedKill = killLater.Token.Register(() => Kill(process));
        // Killing the process ends its outputs: the reads below then return.
        await using var kill = timeout.Token.Register(() =>
        {
            if (cancellationToken.IsCancellationRequested && start.GracefulStop is { } grace && !OperatingSystem.IsWindows()
                && PosixSignals.Interrupt(process))
            {
                killLater.CancelAfter(grace);
                return;
            }

            Kill(process);
        });
        try
        {
            process.StandardInput.Close();
            var error = ReadTailAsync(process.StandardError, onLine: null);
            var output = await ReadTailAsync(process.StandardOutput, start.OnOutputLine);
            var errorText = await error;
            await process.WaitForExitAsync(CancellationToken.None);
            cancellationToken.ThrowIfCancellationRequested();
            var timedOut = timeout.IsCancellationRequested;
            return new ChildProcessResult(timedOut ? -1 : process.ExitCode, output, errorText, timedOut);
        }
        finally
        {
            Kill(process);
        }
    }

    /// <summary>Reads to the end, keeping the last <see cref="MaxOutputLength"/> characters, and hands over each line.</summary>
    private static async Task<string> ReadTailAsync(StreamReader reader, Action<string>? onLine)
    {
        var kept = new StringBuilder();
        var line = onLine is null ? null : new StringBuilder();
        var buffer = new char[4096];
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory())) > 0)
        {
            kept.Append(buffer, 0, read);
            if (kept.Length > MaxOutputLength)
            {
                kept.Remove(0, kept.Length - MaxOutputLength);
            }

            if (line is not null)
            {
                SplitLines(buffer.AsSpan(0, read), line, onLine!);
            }
        }

        if (line is { Length: > 0 })
        {
            onLine!(line.ToString());
        }

        return kept.ToString();
    }

    private static void SplitLines(ReadOnlySpan<char> chunk, StringBuilder line, Action<string> onLine)
    {
        foreach (var c in chunk)
        {
            if (c == '\n')
            {
                var length = line.Length > 0 && line[^1] == '\r' ? line.Length - 1 : line.Length;
                onLine(line.ToString(0, length));
                line.Clear();
            }
            else if (line.Length < MaxLineLength)
            {
                line.Append(c);
            }
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // Already gone.
        }
    }
}
