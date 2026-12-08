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

        try
        {
            using var host = AgentHost.Build(commandLine!);
            if (commandLine!.Verb == AgentVerb.Run)
            {
                await host.RunAsync().ConfigureAwait(false);
                return host.Services.GetRequiredService<AgentExitStatus>().ExitCode;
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
