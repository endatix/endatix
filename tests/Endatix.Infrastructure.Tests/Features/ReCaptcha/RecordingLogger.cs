using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Tests.Features.ReCaptcha;

/// <summary>Captures the level, EventId and rendered message of every log call so tests can assert on them.</summary>
internal sealed class RecordingLogger<T> : ILogger<T>
{
    public List<(LogLevel Level, int EventId)> Entries { get; } = [];

    /// <summary>The rendered messages, in the order of <see cref="Entries"/>.</summary>
    public List<string> Messages { get; } = [];

    /// <summary>The exception passed with each log call, in the order of <see cref="Entries"/>.</summary>
    public List<Exception?> Exceptions { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        // A background service logs from its own thread.
        lock (Entries)
        {
            Entries.Add((logLevel, eventId.Id));
            Messages.Add(formatter(state, exception));
            Exceptions.Add(exception);
        }
    }
}
