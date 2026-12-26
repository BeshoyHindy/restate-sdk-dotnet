using Restate.Sdk.Internal.Journal;

namespace Restate.Sdk.Internal.StateMachine;

/// <summary>
///     Whether the handler has been told that this attempt suspends. From then on the attempt can
///     only suspend: context operations throw, and what the handler returns or throws is ignored.
/// </summary>
/// <param name="untilRunsEnd">Waits for the runs that execute, whose results would be lost.</param>
internal sealed class SuspensionNotice(Func<Task>? untilRunsEnd = null)
{
    private readonly HashSet<RunCompletion> _runs = [];
    private volatile bool _given;

    public bool Given => _given;

    /// <summary>The runs whose results the next attempt may go on from.</summary>
    public RunCompletion[] Runs
    {
        get
        {
            lock (_runs)
            {
                return [.. _runs];
            }
        }
    }

    public void Give()
    {
        _given = true;
    }

    public void Add(RunCompletion run)
    {
        lock (_runs)
        {
            _runs.Add(run);
        }
    }

    public Task UntilRunsEndAsync()
    {
        return untilRunsEnd?.Invoke() ?? Task.CompletedTask;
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
/// <param name="arrivalOrder">The position among the delivered results at which the waits were given up.</param>
internal sealed class SuspensionException(SuspensionNotice? notice = null, long arrivalOrder = 0)
    : Exception("The invocation is suspending: the input stream closed while a durable operation was pending.")
{
    public long ArrivalOrder => arrivalOrder;

    /// <summary>Records that this exception reaches the handler. A poisoned wait nobody awaits does not count.</summary>
    public void Tell()
    {
        notice?.Give();
    }

    /// <summary>
    ///     Waits for the runs that execute, before the handler is told. Another attempt would execute them
    ///     again, and the handler may dispose what they use when it unwinds.
    /// </summary>
    public Task UntilRunsEndAsync()
    {
        return notice?.UntilRunsEndAsync() ?? Task.CompletedTask;
    }

    /// <summary>Records which outcome of a run ends the wait that suspends.</summary>
    public void WaitFor(RunCompletion run, bool success, bool failure)
    {
        run.WaitFor(success, failure);
        notice?.Add(run);
    }
}
