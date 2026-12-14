using BackupHub.Agent.Configuration;
using BackupHub.Agent.Enrollment;
using BackupHub.Agent.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace BackupHub.Agent;

internal static class Program
{
    private const int Success = 0;
    private const int Failure = 1;
    private const int UsageError = 2;
    private const int AlreadyEnrolled = 3;

    public static async Task<int> Main(string[] args)
    {
        if (!AgentCommandLine.TryParse(args, out var commandLine, out var error))
        {
            await Console.Error.WriteLineAsync(error).ConfigureAwait(false);
            await Console.Error.WriteLineAsync(AgentCommandLine.Usage).ConfigureAwait(false);
            return UsageError;
        }

        if (commandLine!.Verb == AgentVerb.Init)
        {
            return await InitAsync(commandLine).ConfigureAwait(false);
        }

        try
        {
            using var host = AgentHost.Build(commandLine!);
            if (commandLine!.Verb == AgentVerb.Run)
            {
                await host.RunAsync().ConfigureAwait(false);
                return host.Services.GetRequiredService<AgentExitStatus>().ExitCode;
            }

            if (commandLine.Verb == AgentVerb.UpdateGuard)
            {
                return await host.Services.GetRequiredService<Updates.UpdateGuard>().RunAsync(CancellationToken.None).ConfigureAwait(false);
            }

            return await EnrollAsync(host, commandLine).ConfigureAwait(false);
        }
        catch (OptionsValidationException e)
        {
            await Console.Error.WriteLineAsync("Invalid configuration:").ConfigureAwait(false);
            foreach (var failure in e.Failures)
            {
                await Console.Error.WriteLineAsync("  - " + failure).ConfigureAwait(false);
            }

            return Failure;
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            await Console.Error.WriteLineAsync(e.Message).ConfigureAwait(false);
            return Failure;
        }
    }

    /// <summary>Before any host: there is no agent.json to load yet.</summary>
    private static async Task<int> InitAsync(AgentCommandLine commandLine)
    {
        try
        {
            switch (AgentConfigInitializer.Initialize(commandLine.ConfigPath, commandLine.Init!, out var failures))
            {
                case AgentInitOutcome.Written:
                    await Console.Out.WriteLineAsync($"Wrote {Path.GetFullPath(commandLine.ConfigPath)}.").ConfigureAwait(false);
                    return Success;
                case AgentInitOutcome.Kept:
                    await Console.Out.WriteLineAsync($"{Path.GetFullPath(commandLine.ConfigPath)} already exists: kept as is.").ConfigureAwait(false);
                    return Success;
                default:
                    await Console.Error.WriteLineAsync("Invalid configuration:").ConfigureAwait(false);
                    foreach (var failure in failures)
                    {
                        await Console.Error.WriteLineAsync("  - " + failure).ConfigureAwait(false);
                    }

                    return UsageError;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            await Console.Error.WriteLineAsync(e.Message).ConfigureAwait(false);
            return Failure;
        }
    }

    private static async Task<int> EnrollAsync(IHost host, AgentCommandLine commandLine)
    {
        // Configuration errors first: they are the ones the operator fixes before anything else.
        _ = host.Services.GetRequiredService<IOptions<Configuration.AgentOptions>>().Value;
        var token = commandLine.ReadToken(Console.In);
        if (token is null)
        {
            await Console.Error.WriteLineAsync(
                $"No enrollment token: set {AgentCommandLine.TokenEnvironmentVariable} or pass it on the standard input with --token-stdin.").ConfigureAwait(false);
            return UsageError;
        }

        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancellation.Cancel();
        };

        try
        {
            await host.Services.GetRequiredService<AgentEnroller>().EnrollAsync(token, cancellation.Token).ConfigureAwait(false);
            return Success;
        }
        catch (EnrollmentException e)
        {
            await Console.Error.WriteLineAsync(e.Message).ConfigureAwait(false);
            return e.Failure == EnrollmentFailure.AlreadyEnrolled ? AlreadyEnrolled : Failure;
        }
    }
}
