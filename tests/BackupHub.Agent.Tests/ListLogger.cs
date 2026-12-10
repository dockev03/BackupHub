using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace BackupHub.Agent.Tests;

/// <summary>Keeps every formatted message, with its exception, at every level.</summary>
internal sealed class ListLogger<T> : ILogger<T>
{
    private readonly ConcurrentQueue<string> _messages = new();

    public IReadOnlyList<string> Messages => [.. _messages];

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        var message = formatter(state, exception);
        _messages.Enqueue(exception is null ? message : $"{message} {exception}");
    }
}
