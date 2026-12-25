using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Endatix.Messaging.RabbitMQ.Tests;

internal sealed class CapturedLogs : ILoggerProvider, ILogger
{
    private readonly ConcurrentQueue<(string? Name, string Text)> _entries = new();

    public string Text => string.Join('\n', _entries.Select(entry => entry.Text));

    public bool Contain(string eventName) => _entries.Any(entry => entry.Name == eventName);

    public int Count(string eventName) => _entries.Count(entry => entry.Name == eventName);

    public ILogger CreateLogger(string categoryName) => this;

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) =>
        _entries.Enqueue((eventId.Name, $"{formatter(state, exception)} {exception}"));

    public void Dispose()
    {
        // Nothing to free.
    }
}
