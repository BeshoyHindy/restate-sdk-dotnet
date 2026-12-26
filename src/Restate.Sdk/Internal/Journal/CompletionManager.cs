using System.Collections.Concurrent;
using Restate.Sdk.Internal.StateMachine;

namespace Restate.Sdk.Internal.Journal;

/// <summary>
///     Monotonic counter, shared by the completion managers of one invocation, that numbers the
///     results the runtime delivers. Replayed notifications are numbered as the resume drain
///     reads them, so a wait settled before the handler resumed still knows where it sat in the
///     journaled completion order — which is what lets a combinator replay the branch the
///     original attempt took. Positions start at 1; 0 means no result was ever delivered.
/// </summary>
internal sealed class ArrivalClock
{
    private long _last;

    public long Next()
    {
        return Interlocked.Increment(ref _last);
    }
}

/// <summary>
///     A durable wait, plus the position at which the runtime delivered its result.
/// </summary>
internal class CompletionSource : TaskCompletionSource<CompletionResult>
{
    private long _arrivalOrder;

    public CompletionSource() : base(TaskCreationOptions.RunContinuationsAsynchronously)
    {
    }

    /// <summary>
    ///     The <see cref="ArrivalClock" /> position of the delivered result, or 0 when no result
    ///     was delivered: still pending or poisoned. A cancelled wait has the position of the cancel, and
    ///     a Run executed in this attempt the position at which its result was written.
    /// </summary>
    public long ArrivalOrder
    {
        get => Interlocked.Read(ref _arrivalOrder);
        set => Interlocked.Exchange(ref _arrivalOrder, value);
    }

    /// <summary>
    ///     Fails the wait and marks the exception as observed, because the handler may never await it.
    ///     Returns false when the wait has already settled.
    /// </summary>
    public bool Fail(Exception exception)
    {
        if (!TrySetException(exception))
            return false;

        _ = Task.Exception;
        return true;
    }
}

/// <summary>
///     The result of a <c>RunAsync</c> that executes in this attempt, and what the handler does with it. A
///     suspension names the run when the next attempt can go on from its result, so that Restate starts
///     that attempt at once.
/// </summary>
/// <param name="id">The completion id of the run.</param>
internal sealed class RunCompletion(int id) : CompletionSource
{
    private volatile bool _decidesByFailing;
    private volatile bool _decidesBySucceeding;
    private volatile bool _isUsed;
    private volatile bool _isWaitedFor;

    public int Id => id;

    /// <summary>Whether the run ended while the handler was about to suspend. Set under the gate.</summary>
    public bool EndedLate { get; set; }

    /// <summary>Records that the handler awaits the run or that a combinator took it.</summary>
    public void Use()
    {
        _isUsed = true;
    }

    /// <summary>Records which outcome of the run ends the wait of a combinator that suspends.</summary>
    public void WaitFor(bool success, bool failure)
    {
        _isWaitedFor = true;
        _decidesBySucceeding |= success;
        _decidesByFailing |= failure;
    }

    /// <summary>Whether the run has a result that the next attempt can go on from.</summary>
    public bool Wakes => Task.IsCompletedSuccessfully
        ? _decidesBySucceeding || IsUsedLate
        : Task.Exception?.InnerException is TerminalException && (_decidesByFailing || IsUsedLate);

    /// <summary>Why the run failed without a result that the handler needs, or null.</summary>
    public Exception? MissingResult =>
        (_isWaitedFor || IsUsedLate)
        && Task.Exception?.InnerException is RunWithoutResultException { InnerException: not SuspensionException and var cause }
            ? cause
            : null;

    // A handler that got the result before its other waits gave up went on from it in this attempt.
    private bool IsUsedLate => _isUsed && EndedLate;
}

/// <summary>
///     Discriminated union that avoids boxing CompletionResult (a struct) when stored
///     in ConcurrentDictionary. Holds either a TCS, a CompletionResult, or a TerminalException.
///     Early results and failures carry the arrival position they were delivered at, so it
///     survives the hand-over to the TCS the handler registers later.
/// </summary>
internal readonly struct CompletionSlot
{
    private readonly object? _ref;
    private readonly CompletionResult _result;
    public SlotKind Kind { get; }

    public enum SlotKind : byte { Tcs, Result, Failure }

    public CompletionSlot(CompletionSource tcs)
    {
        _ref = tcs;
        _result = default;
        Kind = SlotKind.Tcs;
        ArrivalOrder = 0;
    }

    public CompletionSlot(CompletionResult result, long arrivalOrder)
    {
        _ref = null;
        _result = result;
        Kind = SlotKind.Result;
        ArrivalOrder = arrivalOrder;
    }

    public CompletionSlot(TerminalException ex, long arrivalOrder)
    {
        _ref = ex;
        _result = default;
        Kind = SlotKind.Failure;
        ArrivalOrder = arrivalOrder;
    }

    public CompletionSource Tcs => (CompletionSource)_ref!;
    public CompletionResult Result => _result;
    public TerminalException Exception => (TerminalException)_ref!;

    /// <summary>The arrival position of the stored result or failure; 0 for a pending TCS.</summary>
    public long ArrivalOrder { get; }
}

// ConcurrentDictionary is required here: the handler thread calls GetOrRegister while
// ProcessIncomingMessagesAsync (running on a separate Task) calls TryComplete/TryFail.
// Early completions are stored so notifications arriving before registration are not lost.
/// <typeparam name="TKey">
///     The key the runtime addresses a wait by: a completion id, a signal index, or a signal name.
/// </typeparam>
internal sealed class CompletionManager<TKey> where TKey : notnull
{
    private readonly ConcurrentDictionary<TKey, CompletionSlot> _slots = new();

    // Shared with the other managers of the same invocation, so results delivered to different
    // managers (a call and an awakeable raced against each other) stay comparable.
    private readonly ArrivalClock _arrivals;
    private readonly SuspensionNotice? _suspension;
    private readonly bool _firstDeliveryWins;

    // Held while a delivery takes a wait out of the slots, so that a suspension names every wait.
    private readonly Lock _delivering = new();

    // Set once when the input stream closes or the host stops. After that point no completion can ever
    // arrive, so every pending wait — and every wait registered afterwards — is
    // unresolvable and fails with SuspensionException.
    private volatile bool _poisoned;

    // The position among the delivered results at which that happened; written before the flag.
    private long _poisonedAt;

    // Set once when the runtime delivers the built-in CANCEL signal. Every pending wait —
    // and every wait registered afterwards — fails with this terminal exception so the
    // handler unwinds deterministically. Takes precedence over poisoning: a cancelled
    // invocation must fail terminally, not suspend into a wake-up loop.
    private volatile TerminalException? _terminalFault;

    // The position of the CANCEL signal among the delivered results; written before the fault.
    private long _faultOrder;

    /// <param name="arrivals">
    ///     The clock numbering delivered results, shared with the invocation's other managers.
    ///     A manager given none numbers its own arrivals, which is enough when nothing compares
    ///     its waits with another manager's.
    /// </param>
    /// <param name="suspension">What a wait that suspends records once its exception reaches the handler.</param>
    /// <param name="firstDeliveryWins">
    ///     True where a key stands for one wait but can be delivered to more than once, such as an
    ///     awakeable that is resolved twice. Every attempt then sees the first delivery.
    /// </param>
    public CompletionManager(ArrivalClock? arrivals = null, SuspensionNotice? suspension = null,
        bool firstDeliveryWins = false)
    {
        _arrivals = arrivals ?? new ArrivalClock();
        _suspension = suspension;
        _firstDeliveryWins = firstDeliveryWins;
    }

    public CompletionSource Register(TKey entryIndex)
    {
        var tcs = new CompletionSource();
        if (_slots.TryAdd(entryIndex, new CompletionSlot(tcs)))
        {
            // Double-check after insertion: closes the race where Poison()/FailAllWith()
            // enumerates the dictionary concurrently with this registration, and makes waits
            // registered after the input closed (or cancellation) fail immediately.
            if (_terminalFault is { } fault)
                FailWithFault(tcs, fault);
            else if (_poisoned)
                FailWithSuspension(tcs);
            return tcs;
        }

        // Slot already occupied — either an early completion or a duplicate registration.
        if (_slots.TryRemove(entryIndex, out var slot))
        {
            if (slot.Kind == CompletionSlot.SlotKind.Tcs)
                throw new InvalidOperationException($"Entry {entryIndex} already registered");

            // Early completion arrived before registration — resolve the TCS immediately,
            // carrying over the position the result was delivered at.
            tcs.ArrivalOrder = slot.ArrivalOrder;
            if (slot.Kind == CompletionSlot.SlotKind.Result)
                tcs.SetResult(slot.Result);
            else if (slot.Kind == CompletionSlot.SlotKind.Failure)
                tcs.Fail(slot.Exception);

            _slots.TryAdd(entryIndex, new CompletionSlot(tcs));
        }

        if (_terminalFault is { } lateFault)
            FailWithFault(tcs, lateFault);
        else if (_poisoned)
            FailWithSuspension(tcs);
        return tcs;
    }

    public CompletionSource GetOrRegister(TKey entryIndex)
    {
        var slot = _slots.GetOrAdd(entryIndex, static _ => new CompletionSlot(new CompletionSource()));

        if (slot.Kind == CompletionSlot.SlotKind.Tcs)
        {
            // Double-check after insertion (see Register). Failing a wait is a no-op on
            // slots that already resolved, so early results are never clobbered.
            if (_terminalFault is { } fault)
                FailWithFault(slot.Tcs, fault);
            else if (_poisoned)
                FailWithSuspension(slot.Tcs);
            return slot.Tcs;
        }

        // An early completion arrived before we registered. One delivered after a cancel comes too
        // late: when the cancel arrived, it failed this wait.
        CompletionSource earlyTcs;
        if (_terminalFault is { } cancelled && slot.ArrivalOrder > _faultOrder)
        {
            earlyTcs = new CompletionSource();
            FailWithFault(earlyTcs, cancelled);
        }
        else
        {
            earlyTcs = Resolved(slot);
        }

        // Replace the stored value with the TCS (not strictly required, but keeps the dictionary clean).
        _slots.TryUpdate(entryIndex, new CompletionSlot(earlyTcs), slot);
        return earlyTcs;
    }

    /// <summary>
    ///     The outcome the runtime already delivered for a replayed Run, or null. It counts also
    ///     when it was delivered after a cancel, because undo steps run then. No wait is registered,
    ///     so neither a cancel nor the end of the input can settle a Run that has to execute again.
    /// </summary>
    public CompletionSource? FindDelivered(TKey entryIndex)
    {
        return _slots.TryGetValue(entryIndex, out var slot) && slot.Kind != CompletionSlot.SlotKind.Tcs
            ? Resolved(slot)
            : null;
    }

    /// <summary>
    ///     Reads a result the runtime already delivered to a slot nothing is waiting on, leaving
    ///     the slot as it is. Returns false while the slot is empty, holds a registered wait, or
    ///     holds a failure. Peeking registers nothing, so the notification it reads is never
    ///     advertised in the SuspensionMessage and is never poisoned on EOF — which is what a
    ///     call's invocation-id notification needs, since no wait is ever registered for it.
    /// </summary>
    public bool TryPeekResult(TKey entryIndex, out CompletionResult result)
    {
        if (_slots.TryGetValue(entryIndex, out var slot) && slot.Kind == CompletionSlot.SlotKind.Result)
        {
            result = slot.Result;
            return true;
        }

        result = default;
        return false;
    }

    public bool TryComplete(TKey entryIndex, CompletionResult result)
    {
        return !IsRepeated(entryIndex) && Deliver(entryIndex, new CompletionSlot(result, _arrivals.Next()));
    }

    public bool TryFail(TKey entryIndex, ushort code, string message)
    {
        return !IsRepeated(entryIndex)
               && Deliver(entryIndex, new CompletionSlot(new TerminalException(message, code), _arrivals.Next()));
    }

    private bool Deliver(TKey entryIndex, in CompletionSlot delivery)
    {
        lock (_delivering)
        {
            while (true)
            {
                if (_slots.TryRemove(entryIndex, out var slot) && slot.Kind == CompletionSlot.SlotKind.Tcs)
                {
                    // The cancel fails the wait, also when the handler registered it only just now and
                    // has not failed it yet.
                    if (_terminalFault is { } fault)
                        FailWithFault(slot.Tcs, fault);
                    else if (Settle(slot.Tcs, delivery))
                        return true;

                    // The wait suspended before its result came. The attempt has to name it, or Restate
                    // does not start the next one, which gets the result.
                    if (IsSuspensionFault(slot.Tcs.Task))
                        _slots.TryAdd(entryIndex, slot);
                    return false;
                }

                // No handler registered yet — store the outcome for later delivery. The handler may
                // register the wait just now, and then it gets the outcome in the next round.
                if (_slots.TryAdd(entryIndex, delivery))
                    return true;
            }
        }
    }

    public void CancelAll()
    {
        foreach (var pair in _slots)
        {
            if (pair.Value.Kind == CompletionSlot.SlotKind.Tcs)
                pair.Value.Tcs.TrySetCanceled();
        }

        _slots.Clear();
    }

    /// <summary>
    ///     Marks the manager as poisoned (input stream closed, or the host stops) and fails every pending wait
    ///     with <see cref="SuspensionException" />. Idempotent. Slots holding early results
    ///     or failures are untouched — those completions were already delivered.
    /// </summary>
    /// <param name="arrivalOrder">The position among the delivered results, the same on every call.</param>
    public void Poison(long arrivalOrder = 0)
    {
        _poisonedAt = arrivalOrder;
        _poisoned = true;

        foreach (var pair in _slots)
        {
            if (pair.Value.Kind == CompletionSlot.SlotKind.Tcs)
                FailWithSuspension(pair.Value.Tcs);
        }
    }

    /// <summary>
    ///     Fails every pending wait — and every wait registered afterwards — with the given
    ///     terminal exception. Used when the runtime delivers the built-in CANCEL signal.
    ///     Results delivered before the cancel still resolve their waits. Results delivered after
    ///     it do not, so a replay fails the waits that failed when the cancel arrived. A second
    ///     cancel changes nothing.
    /// </summary>
    /// <param name="exception">What every wait fails with.</param>
    /// <param name="arrivalOrder">The position of the cancel among the delivered results.</param>
    public void FailAllWith(TerminalException exception, long arrivalOrder)
    {
        if (_terminalFault is not null)
            return;

        _faultOrder = arrivalOrder;
        _terminalFault = exception;

        foreach (var pair in _slots)
        {
            if (pair.Value.Kind == CompletionSlot.SlotKind.Tcs)
                FailWithFault(pair.Value.Tcs, exception);
        }
    }

    /// <summary>
    ///     Collects the ids of every unresolved wait: slots whose task is still incomplete or
    ///     faulted with <see cref="SuspensionException" />. The keys are the protocol completion
    ///     ids / signal indices the runtime must observe to resume the invocation. Sorted for
    ///     deterministic wire output.
    /// </summary>
    public List<TKey> CollectPendingIds()
    {
        var ids = new List<TKey>();
        lock (_delivering)
        {
            foreach (var pair in _slots)
            {
                if (pair.Value.Kind != CompletionSlot.SlotKind.Tcs)
                    continue;

                var task = pair.Value.Tcs.Task;
                if (!task.IsCompleted || IsSuspensionFault(task))
                    ids.Add(pair.Key);
            }
        }

        ids.Sort();
        return ids;
    }

    /// <summary>Whether a delivery comes after the one that counts and has to be ignored.</summary>
    private bool IsRepeated(TKey entryIndex)
    {
        return _firstDeliveryWins
               && _slots.TryGetValue(entryIndex, out var slot)
               && (slot.Kind != CompletionSlot.SlotKind.Tcs || slot.Tcs.Task.IsCompleted);
    }

    private void FailWithFault(CompletionSource tcs, TerminalException fault)
    {
        // A wait that already has its result keeps the position of that result.
        if (tcs.Task.IsCompleted)
            return;

        tcs.ArrivalOrder = _faultOrder;
        tcs.Fail(fault);
    }

    /// <summary>A settled wait that keeps the position its early result or failure was delivered at.</summary>
    private static CompletionSource Resolved(in CompletionSlot slot)
    {
        var tcs = new CompletionSource();
        Settle(tcs, slot);
        return tcs;
    }

    /// <summary>Hands a delivered outcome to a wait. Returns false when the wait has already settled.</summary>
    private static bool Settle(CompletionSource tcs, in CompletionSlot delivery)
    {
        // Before the wait settles, so a handler woken by it already observes the position.
        tcs.ArrivalOrder = delivery.ArrivalOrder;
        return delivery.Kind == CompletionSlot.SlotKind.Result
            ? tcs.TrySetResult(delivery.Result)
            : tcs.Fail(delivery.Exception);
    }

    private void FailWithSuspension(CompletionSource tcs)
    {
        tcs.Fail(new SuspensionException(_suspension, _poisonedAt));
    }

    private static bool IsSuspensionFault(Task task)
    {
        if (!task.IsFaulted)
            return false;

        foreach (var inner in task.Exception!.InnerExceptions)
        {
            if (inner is SuspensionException)
                return true;
        }

        return false;
    }
}
