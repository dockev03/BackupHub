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
/// <param name="Input">
/// Written first on the standard input, in UTF-8 (06d: the password the MongoDB tools read there); then the input
/// is closed, or the stream of the run follows. Never logged.
/// </param>
/// <param name="KeptOutputLength">
/// How much of the standard output is kept (07a-1: <c>restic snapshots --json</c> writes one long line); null keeps
/// <see cref="ChildProcessRunner.MaxOutputLength"/>. The standard error always keeps that much.
/// </param>
public sealed record ChildProcessStart(
    string ExecutablePath,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string> Environment,
    TimeSpan Timeout,
    Action<string>? OnOutputLine = null,
    TimeSpan? GracefulStop = null,
    string? Input = null,
    int? KeptOutputLength = null)
{
    /// <summary>Never shows the environment nor the input: they hold secrets.</summary>
    public sealed override string ToString() => $"ChildProcessStart {{ ExecutablePath = {ExecutablePath}, *** }}";
}

/// <param name="StandardOutput">The last <see cref="ChildProcessRunner.MaxOutputLength"/> characters at most.</param>
/// <param name="StandardError">The last <see cref="ChildProcessRunner.MaxOutputLength"/> characters at most.</param>
/// <param name="TimedOut">The process was killed after <see cref="ChildProcessStart.Timeout"/>; <c>ExitCode</c> is then meaningless.</param>
public sealed record ChildProcessResult(int ExitCode, string StandardOutput, string StandardError, bool TimedOut);

/// <summary>Both ends of <see cref="ChildProcessRunner.PipeAsync"/>.</summary>
/// <param name="Producer">Its <c>StandardOutput</c> is empty: everything went to the consumer.</param>
/// <param name="BytesCopied">What the consumer received.</param>
/// <param name="ConsumerKilled">The consumer was stopped before the end of its input (the producer failed, or the consumer stopped reading).</param>
public sealed record ChildProcessPipeResult(ChildProcessResult Producer, ChildProcessResult Consumer, long BytesCopied, bool ConsumerKilled);

/// <summary>The binary could not be started (missing, not executable).</summary>
public sealed class ChildProcessStartException(string message, Exception innerException) : Exception(message, innerException);

/// <summary>
/// Runs a child process without a shell: the executable is started directly, each argument passed as is (no quoting,
/// no expansion). Standard input receives <see cref="ChildProcessStart.Input"/> (and a stream, for
/// <see cref="RunAsync(ChildProcessStart, Stream?, CancellationToken)"/>) and is closed, both outputs are read to the end and bounded, and the whole process tree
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
    public static Task<ChildProcessResult> RunAsync(ChildProcessStart start, CancellationToken cancellationToken) =>
        RunAsync(start, input: null, cancellationToken);

    /// <summary>
    /// Same, with <paramref name="input"/> copied to the end into the standard input after <see cref="ChildProcessStart.Input"/>
    /// (06d: a SQLite copy into <c>restic backup --stdin</c>). When the process stops reading, the copy stops: its exit
    /// code says why. A failure to read <paramref name="input"/> kills the process, so that it never takes a cut stream
    /// for a complete one, and is thrown.
    /// </summary>
    /// <exception cref="ChildProcessStartException">The executable could not be started.</exception>
    /// <exception cref="OperationCanceledException">Cancelled: the process was killed.</exception>
    public static async Task<ChildProcessResult> RunAsync(ChildProcessStart start, Stream? input, CancellationToken cancellationToken)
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
            var error = ReadTailAsync(process.StandardError, onLine: null);
            var outputReading = ReadTailAsync(process.StandardOutput, start.OnOutputLine, start.KeptOutputLength ?? MaxOutputLength);
            try
            {
                if (await WriteInputAsync(process.StandardInput.BaseStream, start.Input) && input is not null)
                {
                    await CopyAsync(input, process.StandardInput.BaseStream);
                }
            }
            catch (IOException) when (!cancellationToken.IsCancellationRequested)
            {
                // Reading the input failed (a write failure is caught by CopyAsync): the process must not see its end.
                Kill(process);
                throw;
            }

            CloseInput(process);
            var output = await outputReading;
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

    /// <summary>
    /// Runs <paramref name="producer"/> and streams its standard output, as bytes, into the standard input of
    /// <paramref name="consumer"/> (06b: <c>restic dump</c> into a database client): no shell, no file on disk. When the
    /// producer fails, the consumer is killed instead of seeing the end of its input, so that it does not take a cut
    /// stream for a complete one; when the consumer stops reading, the producer is killed. The timeout and the graceful
    /// stop are the producer's; cancellation kills both trees.
    /// </summary>
    /// <exception cref="ChildProcessStartException">One of the executables could not be started (the other is killed).</exception>
    /// <exception cref="OperationCanceledException">Cancelled: both processes were killed.</exception>
    public static async Task<ChildProcessPipeResult> PipeAsync(ChildProcessStart producer, ChildProcessStart consumer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(producer);
        ArgumentNullException.ThrowIfNull(consumer);
        using var sink = Start(consumer);
        Process source;
        try
        {
            source = Start(producer);
        }
        catch
        {
            Kill(sink);
            throw;
        }

        using var sourceProcess = source;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(producer.Timeout);
        using var killLater = new CancellationTokenSource();
        await using var delayedKill = killLater.Token.Register(() =>
        {
            Kill(source);
            Kill(sink);
        });
        await using var kill = timeout.Token.Register(() =>
        {
            // The consumer goes first: a cut input must never be taken for a complete one.
            Kill(sink);
            if (cancellationToken.IsCancellationRequested && producer.GracefulStop is { } grace && !OperatingSystem.IsWindows()
                && PosixSignals.Interrupt(source))
            {
                killLater.CancelAfter(grace);
                return;
            }

            Kill(source);
        });
        try
        {
            var sourceError = ReadTailAsync(source.StandardError, onLine: null);
            var sinkError = ReadTailAsync(sink.StandardError, onLine: null);
            var sinkOutput = ReadTailAsync(sink.StandardOutput, consumer.OnOutputLine);
            await WriteInputAsync(source.StandardInput.BaseStream, producer.Input);
            CloseInput(source);
            var copied = await WriteInputAsync(sink.StandardInput.BaseStream, consumer.Input)
                ? await CopyAsync(source.StandardOutput.BaseStream, sink.StandardInput.BaseStream)
                : (0, true);
            if (copied.WriteFailed)
            {
                // Nobody reads the producer any more: it would wait forever on a full pipe.
                Kill(source);
            }

            await source.WaitForExitAsync(CancellationToken.None);
            var sourceFailed = timeout.IsCancellationRequested || source.ExitCode != 0;
            if (sourceFailed || copied.WriteFailed)
            {
                Kill(sink);
            }
            else
            {
                // The whole stream went through: the end of the input tells the client to finish its work.
                try
                {
                    sink.StandardInput.Close();
                }
                catch (IOException)
                {
                    // The client is already gone: its exit code says why.
                }
            }

            var sourceErrorText = await sourceError;
            var sinkErrorText = await sinkError;
            var sinkOutputText = await sinkOutput;
            await sink.WaitForExitAsync(CancellationToken.None);
            cancellationToken.ThrowIfCancellationRequested();
            var timedOut = timeout.IsCancellationRequested;
            return new ChildProcessPipeResult(
                new ChildProcessResult(timedOut ? -1 : source.ExitCode, string.Empty, sourceErrorText, timedOut),
                new ChildProcessResult(timedOut ? -1 : sink.ExitCode, sinkOutputText, sinkErrorText, timedOut),
                copied.Bytes,
                ConsumerKilled: sourceFailed || copied.WriteFailed);
        }
        finally
        {
            Kill(sink);
            Kill(source);
        }
    }

    /// <summary>Writes <paramref name="text"/> (if any) and flushes; false when the reader is gone.</summary>
    private static async Task<bool> WriteInputAsync(Stream to, string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return true;
        }

        var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(text);
        try
        {
            await to.WriteAsync(bytes);
            await to.FlushAsync();
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        finally
        {
            Array.Clear(bytes);
        }
    }

    private static void CloseInput(Process process)
    {
        try
        {
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // The process is already gone: its exit code says why.
        }
    }

    /// <summary>Copies to the end of <paramref name="from"/>; a write that fails (the reader is gone) stops the copy.</summary>
    private static async Task<(long Bytes, bool WriteFailed)> CopyAsync(Stream from, Stream to)
    {
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await from.ReadAsync(buffer.AsMemory())) > 0)
        {
            try
            {
                await to.WriteAsync(buffer.AsMemory(0, read));
            }
            catch (IOException)
            {
                return (total, true);
            }

            total += read;
        }

        try
        {
            await to.FlushAsync();
        }
        catch (IOException)
        {
            return (total, true);
        }

        return (total, false);
    }

    /// <summary>Starts without a shell, with exactly the given environment and the three standard streams redirected.</summary>
    private static Process Start(ChildProcessStart start)
    {
        ArgumentException.ThrowIfNullOrEmpty(start.ExecutablePath);
        var startInfo = new ProcessStartInfo(start.ExecutablePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var argument in start.Arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.Environment.Clear();
        foreach (var (name, value) in start.Environment)
        {
            startInfo.Environment[name] = value;
        }

        var process = new Process { StartInfo = startInfo };
        try
        {
            process.Start();
            return process;
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or IOException)
        {
            process.Dispose();
            throw new ChildProcessStartException($"{Path.GetFileName(start.ExecutablePath)} could not be started.", e);
        }
    }

    /// <summary>Reads to the end, keeping the last <paramref name="keep"/> characters, and hands over each line.</summary>
    private static async Task<string> ReadTailAsync(StreamReader reader, Action<string>? onLine, int keep = MaxOutputLength)
    {
        var kept = new StringBuilder();
        var line = onLine is null ? null : new StringBuilder();
        var buffer = new char[4096];
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory())) > 0)
        {
            kept.Append(buffer, 0, read);
            if (kept.Length > keep)
            {
                kept.Remove(0, kept.Length - keep);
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
