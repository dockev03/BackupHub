using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace BackupHub.Agent.Processes;

/// <summary>
/// A tool run by the agent (restic, rclone). The environment is the whole environment of the child: nothing is
/// inherited from the service (SECURITY.md S5). Secrets go there, never in <see cref="Arguments"/> (visible in <c>ps</c>).
/// </summary>
public sealed record ChildProcessStart(
    string ExecutablePath,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string> Environment,
    TimeSpan Timeout)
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
/// is killed on timeout or cancellation.
/// </summary>
public static class ChildProcessRunner
{
    /// <summary>Characters kept from each output: the end of it, where tools print their conclusion.</summary>
    public const int MaxOutputLength = 64 * 1024;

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
        // Killing the process ends its outputs: the reads below then return.
        await using var kill = timeout.Token.Register(() => Kill(process));
        try
        {
            process.StandardInput.Close();
            var error = ReadTailAsync(process.StandardError);
            var output = await ReadTailAsync(process.StandardOutput);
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

    /// <summary>Reads to the end, keeping the last <see cref="MaxOutputLength"/> characters.</summary>
    private static async Task<string> ReadTailAsync(StreamReader reader)
    {
        var kept = new StringBuilder();
        var buffer = new char[4096];
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory())) > 0)
        {
            kept.Append(buffer, 0, read);
            if (kept.Length > MaxOutputLength)
            {
                kept.Remove(0, kept.Length - MaxOutputLength);
            }
        }

        return kept.ToString();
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
