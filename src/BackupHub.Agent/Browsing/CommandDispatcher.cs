using BackupHub.Agent.Destinations;
using BackupHub.Contracts.V1;
using Microsoft.Extensions.Logging;

namespace BackupHub.Agent.Browsing;

/// <summary>
/// Answers the requests the server sends on the <c>Connect</c> stream. The set is closed (SECURITY.md S4): anything
/// but <c>ListDirectory</c> and <c>TestDestination</c> gets <c>ERROR_UNSUPPORTED</c>. A few requests run at once;
/// beyond, <c>ERROR_BUSY</c>.
/// </summary>
public sealed partial class CommandDispatcher(DirectoryLister lister, DestinationTester tester, ILogger<CommandDispatcher> logger) : IDisposable
{
    public const int MaxConcurrentCommands = 4;

    public const int MaxCorrelationIdLength = 64;

    private readonly SemaphoreSlim _slots = new(MaxConcurrentCommands, MaxConcurrentCommands);

    /// <param name="secrets">Fetches a destination's secrets on the channel of the stream the message came from.</param>
    /// <returns>The response to send, or null when the message calls for none (<c>Welcome</c>, no correlation id).</returns>
    public async Task<CommandResponse?> HandleAsync(ServerMessage message, IDestinationSecretsClient secrets, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.PayloadCase == ServerMessage.PayloadOneofCase.Welcome)
        {
            return null;
        }

        if (string.IsNullOrEmpty(message.CorrelationId) || message.CorrelationId.Length > MaxCorrelationIdLength)
        {
            LogNoCorrelation(logger, message.PayloadCase);
            return null;
        }

        var response = new CommandResponse { CorrelationId = message.CorrelationId };
        if (message.PayloadCase is not (ServerMessage.PayloadOneofCase.ListDirectory or ServerMessage.PayloadOneofCase.TestDestination))
        {
            // An unknown oneof case reads as None: the server speaks a newer protocol, or something is wrong.
            LogUnsupported(logger, message.PayloadCase);
            return Fail(response, ResponseStatus.ErrorUnsupported, "Unknown command.");
        }

        if (!await _slots.WaitAsync(0, cancellationToken))
        {
            return Fail(response, ResponseStatus.ErrorBusy, "Too many requests in progress.");
        }

        try
        {
            if (message.PayloadCase == ServerMessage.PayloadOneofCase.TestDestination)
            {
                // Only a GUID: it goes back to the server as is, never to rclone.
                if (!Guid.TryParseExact(message.TestDestination.DestinationId, "D", out var destinationId))
                {
                    return Fail(response, ResponseStatus.ErrorInvalid, "Invalid destination id.");
                }

                await tester.TestAsync(response, destinationId, secrets, cancellationToken);
                return response;
            }

            var request = message.ListDirectory;
            response.Directory = await Task.Run(() => lister.List(request.Path, request.PageSize, request.PageToken, cancellationToken), cancellationToken);
            response.Status = ResponseStatus.Ok;
            LogListed(logger, response.Directory.Entries.Count);
        }
        catch (BrowsingException e)
        {
            LogRefused(logger, e.Status);
            Fail(response, e.Status, e.Message);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // The agent answers whatever happens; the details stay in its own log.
        catch (Exception e)
#pragma warning restore CA1031
        {
            LogFailed(logger, message.PayloadCase, e);
            Fail(response, ResponseStatus.ErrorInternal, "The command failed on the agent.");
        }
        finally
        {
            _slots.Release();
        }

        return response;
    }

    public void Dispose() => _slots.Dispose();

    private static CommandResponse Fail(CommandResponse response, ResponseStatus status, string message)
    {
        response.ClearResult();
        response.Status = status;
        response.Message = message;
        return response;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Server message {Payload} without a valid correlation id ignored")]
    private static partial void LogNoCorrelation(ILogger logger, ServerMessage.PayloadOneofCase payload);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Unsupported server command {Payload} refused")]
    private static partial void LogUnsupported(ILogger logger, ServerMessage.PayloadOneofCase payload);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Directory listed ({Entries} entries)")]
    private static partial void LogListed(ILogger logger, int entries);

    [LoggerMessage(Level = LogLevel.Information, Message = "Directory listing refused: {Status}")]
    private static partial void LogRefused(ILogger logger, ResponseStatus status);

    [LoggerMessage(Level = LogLevel.Error, Message = "Command {Payload} failed")]
    private static partial void LogFailed(ILogger logger, ServerMessage.PayloadOneofCase payload, Exception exception);
}
