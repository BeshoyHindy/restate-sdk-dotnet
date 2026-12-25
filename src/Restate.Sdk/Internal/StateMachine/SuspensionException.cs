namespace Restate.Sdk.Internal.StateMachine;

/// <summary>
///     Whether the handler has been told that this attempt suspends. From then on the attempt can
///     only suspend: context operations throw, and what the handler returns or throws is ignored.
/// </summary>
internal sealed class SuspensionNotice
{
    private volatile bool _given;

    public bool Given => _given;

    public void Give()
    {
        _given = true;
    }
}

/// <summary>
///     Control-flow exception used to suspend an invocation. When the input stream closes,
///     no completion can ever arrive, so every pending durable wait is poisoned with this
///     exception; it unwinds the handler at exactly the awaits it is blocked on, and
///     <see cref="InvocationHandler" /> converts it into a SuspensionMessage.
///     Deliberately not a <see cref="TerminalException" /> — suspension is not a failure.
/// </summary>
/// <param name="notice">The notice of the attempt the poisoned wait belongs to.</param>
internal sealed class SuspensionException(SuspensionNotice? notice = null)
    : Exception("The invocation is suspending: the input stream closed while a durable operation was pending.")
{
    /// <summary>Records that this exception reaches the handler. A poisoned wait nobody awaits does not count.</summary>
    public void Tell()
    {
        notice?.Give();
    }
}
