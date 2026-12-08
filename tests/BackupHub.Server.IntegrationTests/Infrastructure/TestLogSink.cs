using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace BackupHub.Server.IntegrationTests.Infrastructure;

/// <summary>Collects the formatted log messages of a test server.</summary>
public sealed class TestLogSink : ILoggerProvider
{
    private readonly ConcurrentQueue<string> _messages = new();
    private readonly ConcurrentQueue<string> _all = new();

    /// <summary>Warnings and above.</summary>
    public IReadOnlyList<string> Messages => [.. _messages];

    /// <summary>Every message at the levels the server's configuration lets through, with its exception.</summary>
    public IReadOnlyList<string> AllMessages => [.. _all];

    public ILogger CreateLogger(string categoryName) => new SinkLogger(_messages, _all);

    public void Dispose()
    {
    }

    private sealed class SinkLogger(ConcurrentQueue<string> messages, ConcurrentQueue<string> all) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            all.Enqueue(exception is null ? message : $"{message} {exception}");
            if (logLevel >= LogLevel.Warning)
            {
                messages.Enqueue(message);
            }
        }
    }
}
