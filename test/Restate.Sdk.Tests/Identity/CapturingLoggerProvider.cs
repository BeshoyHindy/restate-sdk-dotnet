using Microsoft.Extensions.Logging;

namespace Restate.Sdk.Tests.Identity;

/// <summary>Keeps every log entry for a test to read.</summary>
internal sealed class CapturingLoggerProvider : ILoggerProvider
{
    private readonly Lock _sync = new();
    private readonly List<(int EventId, LogLevel Level, string Message, Exception? Error)> _entries = [];

    public IReadOnlyList<(int EventId, LogLevel Level, string Message, Exception? Error)> Entries
    {
        get
        {
            lock (_sync) return [.. _entries];
        }
    }

    public ILogger CreateLogger(string categoryName) => new CapturingLogger(this);

    public void Dispose()
    {
    }

    private void Add(int eventId, LogLevel level, string message, Exception? error)
    {
        lock (_sync) _entries.Add((eventId, level, message, error));
    }

    private sealed class CapturingLogger(CapturingLoggerProvider owner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            owner.Add(eventId.Id, logLevel, formatter(state, exception), exception);
        }
    }
}
