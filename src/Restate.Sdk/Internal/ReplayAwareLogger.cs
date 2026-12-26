using System.Collections;
using Microsoft.Extensions.Logging;
using Restate.Sdk.Internal.StateMachine;

namespace Restate.Sdk.Internal;

/// <summary>
///     Wraps an <see cref="ILogger" /> and suppresses output while the invocation is replaying
///     journal entries — the same discipline as <see cref="DurableConsole" />. This prevents
///     duplicate log lines when a handler is re-executed to rebuild its state after a restart.
///     Reads the state machine's live replay state on each call (a field read, no delegate
///     indirection) so output resumes once replay completes.
/// </summary>
internal sealed class ReplayAwareLogger : ILogger
{
    private readonly ILogger _inner;
    private readonly InvocationStateMachine _stateMachine;

    public ReplayAwareLogger(ILogger inner, InvocationStateMachine stateMachine)
    {
        _inner = inner;
        _stateMachine = stateMachine;
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull
    {
        return _inner.BeginScope(state);
    }

    public bool IsEnabled(LogLevel logLevel)
    {
        return !_stateMachine.IsReplaying && _inner.IsEnabled(logLevel);
    }

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (IsEnabled(logLevel))
            _inner.Log(logLevel, eventId, state, exception, formatter);
    }
}

/// <summary>
///     Structured logging scope carrying the invocation ID, the service and the handler, created once per
///     invocation and spanning the handler execution. Implements <see cref="IReadOnlyList{T}" /> of
///     key/value pairs so structured logging providers surface each of them as a field.
/// </summary>
internal sealed class InvocationLogScope(string invocationId, string service, string handler)
    : IReadOnlyList<KeyValuePair<string, object?>>
{
    private string? _cachedToString;

    public KeyValuePair<string, object?> this[int index] => index switch
    {
        0 => new KeyValuePair<string, object?>("InvocationId", invocationId),
        1 => new KeyValuePair<string, object?>("Service", service),
        2 => new KeyValuePair<string, object?>("Handler", handler),
        _ => throw new ArgumentOutOfRangeException(nameof(index))
    };

    public int Count => 3;

    public IEnumerator<KeyValuePair<string, object?>> GetEnumerator()
    {
        for (var i = 0; i < Count; i++)
            yield return this[i];
    }

    IEnumerator IEnumerable.GetEnumerator()
    {
        return GetEnumerator();
    }

    public override string ToString()
    {
        return _cachedToString ??= $"InvocationId:{invocationId} Service:{service} Handler:{handler}";
    }
}
