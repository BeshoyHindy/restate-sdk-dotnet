using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using Restate.Sdk.Internal.Journal;
using Restate.Sdk.Internal.Protocol;
using Restate.Sdk.Internal.Serde;
using Gen = Restate.Sdk.Internal.Protocol.Generated;

namespace Restate.Sdk.Internal.StateMachine;

internal sealed partial class InvocationStateMachine
{
    // ------- Shared replay helpers -------
    //
    // Replayed command payloads never contain the operation's result value — results arrive as
    // notifications keyed by the command's completion id. Every completable replay branch parses
    // that id from the replayed command and resolves through the completion manager, where the
    // replayed notification was already stored (or a live one will land).

    /// <summary>Replays a completable command whose result is required (Run, Call, Attach, GetPromise).</summary>
    private async ValueTask<T> ReplayResultAsync<T>(JournalEntryType expected, CommandFields attempted)
    {
        var replay = TakeReplayEntry(expected, attempted);
        var completion = await AwaitReplayCompletionAsync(replay).ConfigureAwait(false);
        completion.ThrowIfFailure();
        return Deserialize<T>(completion.Value);
    }

    /// <summary>Replays a one-way call; the result is the target invocation id notification.</summary>
    private async ValueTask<InvocationHandle> ReplaySendAsync(CommandFields attempted)
    {
        var replay = TakeReplayEntry(JournalEntryType.OneWayCall, attempted);
        var completion = await AwaitReplayCompletionAsync(replay).ConfigureAwait(false);
        var invocationId = completion.StringValue ?? Encoding.UTF8.GetString(completion.Value.Span);
        return new InvocationHandle(invocationId);
    }

    // ------- Run replay -------
    //
    // A replayed RunCommand does not guarantee a stored completion: the previous attempt may
    // have crashed after the runtime persisted the command but before it persisted the
    // ProposeRunCompletion. The runtime can never complete that id — only the SDK can, by
    // re-executing the closure and proposing its result again. Awaiting would suspend forever.

    /// <summary>
    ///     Takes the next replayed entry as a Run command named <paramref name="name" />. Returns
    ///     <see langword="true" /> when the replayed prefix stored a genuine completion for it;
    ///     <see langword="false" /> when the closure must be re-executed and its result proposed
    ///     for <paramref name="completionId" />.
    /// </summary>
    private bool TryTakeReplayedRunResult(string name, [NotNullWhen(true)] out CompletionSource? stored,
        out uint completionId)
    {
        var replay = TakeReplayEntry(JournalEntryType.Run, new CommandFields { Name = name });
        completionId = ProtobufCodec.ParseCommandCompletionId(replay.CommandType, replay.Result.Span);
        stored = _completions.FindDelivered((int)completionId);
        return stored is not null;
    }

    /// <summary>Awaits and deserializes a stored Run completion.</summary>
    private async ValueTask<T> AwaitRunResultAsync<T>(CompletionSource stored)
    {
        var completion = await stored.Task.ConfigureAwait(false);
        completion.ThrowIfFailure();
        return Deserialize<T>(completion.Value);
    }

    /// <summary>
    ///     Re-executes a replayed Run closure whose proposal was lost and proposes the result for
    ///     the replayed completion id. Mirrors the live path, except the RunCommand itself is not
    ///     re-sent — it is already part of the journal.
    /// </summary>
    private async ValueTask<T> ReExecuteRunAsync<T>(string name, Func<Task<T>> action, uint completionId,
        CancellationToken ct, RetryPolicy? retryPolicy = null)
    {
        Log.SideEffectReExecuting(Logger, name, InvocationId);

        var result = await ExecuteRunClosureAsync(name, action, retryPolicy, completionId, ct)
            .ConfigureAwait(false);
        var serialized = Serialize(result);
        WriteRunProposal(completionId, serialized.Span);
        await FlushAsync(ct).ConfigureAwait(false);
        Log.SideEffectExecuted(Logger, name, InvocationId);
        return result;
    }

    /// <summary>Re-executes a replayed void Run closure (see <see cref="ReExecuteRunAsync{T}" />).</summary>
    private async ValueTask ReExecuteRunAsync(string name, Func<Task> action, uint completionId,
        CancellationToken ct, RetryPolicy? retryPolicy = null)
    {
        Log.SideEffectReExecuting(Logger, name, InvocationId);

        await ExecuteRunClosureAsync(name, action, retryPolicy, completionId, ct)
            .ConfigureAwait(false);

        WriteRunProposal(completionId, ReadOnlySpan<byte>.Empty);
        await FlushAsync(ct).ConfigureAwait(false);
        Log.SideEffectExecuted(Logger, name, InvocationId);
    }

    /// <summary>Re-executes a replayed synchronous Run closure (see <see cref="ReExecuteRunAsync{T}" />).</summary>
    private async ValueTask<T> ReExecuteRunSyncAsync<T>(string name, Func<T> action, uint completionId,
        CancellationToken ct)
    {
        Log.SideEffectReExecuting(Logger, name, InvocationId);

        T result;
        try
        {
            result = action();
        }
        catch (TerminalException failure)
        {
            await RecordRunFailureAsync(name, failure, completionId, ct).ConfigureAwait(false);
            throw;
        }

        var serialized = Serialize(result);
        WriteRunProposal(completionId, serialized.Span);
        await FlushAsync(ct).ConfigureAwait(false);
        Log.SideEffectExecuted(Logger, name, InvocationId);
        return result;
    }

    // ------- Side effects -------

    /// <summary>Runs a synchronous side effect without closure/Task overhead.</summary>
    public ValueTask<T> RunSync<T>(string name, Func<T> action, CancellationToken ct)
    {
        EnsureActive();

        if (State == InvocationState.Replaying)
        {
            return TryTakeReplayedRunResult(name, out var stored, out var replayId)
                ? AwaitRunResultAsync<T>(stored)
                : ReExecuteRunSyncAsync(name, action, replayId, ct);
        }

        var activity = StartOperationActivity("restate.run");
        activity?.SetTag("restate.run.name", name);
        try
        {
            T result;
            try
            {
                result = action();
            }
            catch (TerminalException failure)
            {
                return RecordRunFailureAndRethrowAsync<T>(name, ExceptionDispatchInfo.Capture(failure), ct);
            }

            var serialized = Serialize(result);

            var completionId = NextCompletionId();
            WriteRunCommand(name, completionId);
            WriteRunProposal(completionId, serialized.Span);

            var flushTask = FlushAsync(ct);
            var serializedCopy = CopyToPooled(serialized);
            if (flushTask.IsCompletedSuccessfully)
            {
                _journal.Append(JournalEntry.Completed(JournalEntryType.Run, serializedCopy, name));
                Log.SideEffectExecuted(Logger, name, InvocationId);
                return new ValueTask<T>(result);
            }

            var pending = RunSyncAwaitFlush(flushTask, result, serializedCopy, name, activity);

            // RunSync executes synchronously on the caller's execution context, so
            // StartActivity made this span Activity.Current *in the caller*. The span is
            // disposed by RunSyncAwaitFlush on a forked context, where the automatic
            // Current restore is invisible to the caller — restore it here so subsequent
            // operations don't parent under a stopped "restate.run" span.
            if (activity is not null && ReferenceEquals(Activity.Current, activity))
                Activity.Current = activity.Parent;

            activity = null; // Ownership transferred to RunSyncAwaitFlush.
            return pending;
        }
        finally
        {
            activity?.Dispose();
        }
    }

    /// <summary>
    ///     Journals the terminal failure of a synchronous Run closure, then rethrows it with the
    ///     closure's stack trace (see <see cref="RecordRunFailureAsync" />).
    /// </summary>
    private async ValueTask<T> RecordRunFailureAndRethrowAsync<T>(string name, ExceptionDispatchInfo failure,
        CancellationToken ct)
    {
        await RecordRunFailureAsync(name, (TerminalException)failure.SourceException, null, ct).ConfigureAwait(false);
        failure.Throw();
        return default!; // Unreachable: Throw never returns.
    }

    private async ValueTask<T> RunSyncAwaitFlush<T>(ValueTask flushTask, T result, ReadOnlyMemory<byte> serializedCopy, string name, Activity? activity)
    {
        try
        {
            await flushTask.ConfigureAwait(false);
            _journal.Append(JournalEntry.Completed(JournalEntryType.Run, serializedCopy, name));
            Log.SideEffectExecuted(Logger, name, InvocationId);
            return result;
        }
        finally
        {
            activity?.Dispose();
        }
    }

    public async ValueTask<T> RunAsync<T>(string name, Func<Task<T>> action, CancellationToken ct,
        RetryPolicy? retryPolicy = null)
    {
        EnsureActive();

        if (State == InvocationState.Replaying)
        {
            return TryTakeReplayedRunResult(name, out var stored, out var replayId)
                ? await AwaitRunResultAsync<T>(stored).ConfigureAwait(false)
                : await ReExecuteRunAsync(name, action, replayId, ct, retryPolicy).ConfigureAwait(false);
        }

        using var activity = StartOperationActivity("restate.run");
        activity?.SetTag("restate.run.name", name);

        var result = await ExecuteRunClosureAsync(name, action, retryPolicy, null, ct).ConfigureAwait(false);

        var serialized = Serialize(result);

        var completionId = NextCompletionId();
        WriteRunCommand(name, completionId);
        WriteRunProposal(completionId, serialized.Span);

        await FlushAsync(ct).ConfigureAwait(false);

        _journal.Append(JournalEntry.Completed(JournalEntryType.Run, CopyToPooled(serialized), name));
        Log.SideEffectExecuted(Logger, name, InvocationId);
        return result;
    }

    public async ValueTask RunAsync(string name, Func<Task> action, CancellationToken ct,
        RetryPolicy? retryPolicy = null)
    {
        EnsureActive();

        if (State == InvocationState.Replaying)
        {
            if (TryTakeReplayedRunResult(name, out var stored, out var replayId))
                _ = await stored.Task.ConfigureAwait(false);
            else
                await ReExecuteRunAsync(name, action, replayId, ct, retryPolicy).ConfigureAwait(false);
            return;
        }

        using var activity = StartOperationActivity("restate.run");
        activity?.SetTag("restate.run.name", name);

        await ExecuteRunClosureAsync(name, action, retryPolicy, null, ct).ConfigureAwait(false);

        var completionId = NextCompletionId();
        WriteRunCommand(name, completionId);
        WriteRunProposal(completionId, ReadOnlySpan<byte>.Empty);

        await FlushAsync(ct).ConfigureAwait(false);

        _journal.Append(JournalEntry.Completed(JournalEntryType.Run, ReadOnlyMemory<byte>.Empty, name));
        Log.SideEffectExecuted(Logger, name, InvocationId);
    }

    // ------- Retry logic -------

    /// <summary>
    ///     Executes a Run closure, under <paramref name="retryPolicy" /> when one is given. A
    ///     terminal failure — thrown by the closure, or raised when its retries ran out — is
    ///     journaled before it propagates, so a retried or resumed attempt replays the failure
    ///     instead of running the side effect again. <paramref name="replayedId" /> is the completion
    ///     id of the RunCommand when the closure re-executes one that is already journaled.
    /// </summary>
    private async Task<T> ExecuteRunClosureAsync<T>(string name, Func<Task<T>> action, RetryPolicy? retryPolicy,
        uint? replayedId, CancellationToken ct)
    {
        try
        {
            return retryPolicy is not null
                ? await ExecuteWithRetryAsync(name, action, retryPolicy, ct).ConfigureAwait(false)
                : await action().ConfigureAwait(false);
        }
        catch (TerminalException failure)
        {
            await RecordRunFailureAsync(name, failure, replayedId, ct).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    ///     Executes a closure that produces no value on the same path as the generic overload: the
    ///     action is wrapped into one returning a discarded <c>true</c>, so there is a single place
    ///     where the policy is consulted and a run's failure is journaled.
    /// </summary>
    private Task ExecuteRunClosureAsync(string name, Func<Task> action, RetryPolicy? retryPolicy,
        uint? replayedId, CancellationToken ct)
    {
        return ExecuteRunClosureAsync<bool>(name, async () =>
        {
            await action().ConfigureAwait(false);
            return true;
        }, retryPolicy, replayedId, ct);
    }

    /// <summary>
    ///     Retries a closure until it succeeds, fails terminally, or the policy runs out — then
    ///     the last failure becomes a terminal 500 naming the run and the number of attempts.
    /// </summary>
    private async Task<T> ExecuteWithRetryAsync<T>(string name, Func<Task<T>> action, RetryPolicy policy,
        CancellationToken ct)
    {
        var startTime = DateTimeOffset.UtcNow;
        var attempt = 0;

        while (true)
        {
            try
            {
                return await action().ConfigureAwait(false);
            }
            catch (TerminalException)
            {
                throw; // Never retry terminal exceptions
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                var elapsed = DateTimeOffset.UtcNow - startTime;
                if (!policy.ShouldRetry(attempt + 1, elapsed))
                    throw new TerminalException($"Run '{name}' failed after {attempt + 1} attempt(s): {ex.Message}", 500);

                var delay = policy.GetDelay(attempt);
                Log.SideEffectRetrying(Logger, name, attempt + 1, delay, InvocationId);
                await Task.Delay(delay, ct).ConfigureAwait(false);
                attempt++;
            }
        }
    }

    /// <summary>
    ///     Journals a Run whose closure failed terminally by proposing the failure as its result. On
    ///     the live path the RunCommand has not been written yet, so a fresh completion id, its
    ///     command and a journal entry are added. On the re-execution path the command is already
    ///     journaled under the replayed id, so only the proposal is written.
    /// </summary>
    private async ValueTask RecordRunFailureAsync(string name, TerminalException failure, uint? replayedId,
        CancellationToken ct)
    {
        var completionId = replayedId ?? NextCompletionId();

        if (replayedId is null)
            WriteRunCommand(name, completionId);

        WriteCommand(MessageType.ProposeRunCompletion,
            ProtobufCodec.CreateRunProposalFailure(completionId, failure.Code, failure.Message));
        await FlushAsync(ct).ConfigureAwait(false);

        // Append journal entry so _journal.Count advances — subsequent operations
        // (e.g. saga compensations catching this TerminalException) use correct indices.
        if (replayedId is null)
            _journal.Append(JournalEntry.Completed(JournalEntryType.Run, ReadOnlyMemory<byte>.Empty, name));
    }

    private void WriteRunCommand(string name, uint completionId)
    {
        var msg = ProtobufCodec.CreateRunCommand(name, completionId);
        WriteCommand(MessageType.RunCommand, msg);
    }

    private void WriteRunProposal(uint completionId, ReadOnlySpan<byte> serialized)
    {
        var msg = ProtobufCodec.CreateRunProposal(completionId, serialized);
        WriteCommand(MessageType.ProposeRunCompletion, msg);
    }

    // ------- Non-blocking Run (RunAsync) -------

    /// <summary>
    ///     Starts a Run whose result is awaited later. Its command is journaled here, at the call,
    ///     because that is the order in which a replay asks for it. <c>Completion</c> settles when the
    ///     result is written to the journal. <c>Execution</c> hands out the value the closure returned,
    ///     and is null when the journal already holds the result.
    /// </summary>
    public (CompletionSource Completion, Task<T>? Execution) RunFutureAsync<T>(
        string name, Func<Task<T>> action, CancellationToken ct)
    {
        EnsureActive();

        uint completionId;
        if (State == InvocationState.Replaying)
        {
            if (TryTakeReplayedRunResult(name, out var stored, out completionId))
                return (stored, null);

            Log.SideEffectReExecuting(Logger, name, InvocationId);
        }
        else
        {
            completionId = NextCompletionId();
            _journal.Append(JournalEntry.Pending(JournalEntryType.Run, name));
            WriteRunCommand(name, completionId);
        }

        lock (_gate)
        {
            _executingRuns++;
        }

        var completion = new RunCompletion((int)completionId);
        // Nobody may await the execution: a combinator reads a failure from the completion, and a run can
        // fail after its attempt has ended.
        var execution = ExecuteRunFutureAsync(name, action, completionId, completion, ct).Observed();
        return (completion, execution);
    }

    /// <summary>Executes the closure of a RunAsync. It ends on any thread, also after the attempt has ended.</summary>
    private async Task<T> ExecuteRunFutureAsync<T>(string name, Func<Task<T>> action, uint completionId,
        RunCompletion completion, CancellationToken ct)
    {
        InsideRun.Value = true; // Ends with this method.
        try
        {
            T result;
            try
            {
                result = await action().ConfigureAwait(false);
            }
            catch (TerminalException failure)
            {
                var rejection = ProtobufCodec.CreateRunProposalFailure(completionId, failure.Code, failure.Message);
                lock (_gate)
                {
                    WriteRunResult(rejection, completion);
                    completion.Fail(failure);
                }

                await FlushAsync(ct).ConfigureAwait(false);
                throw;
            }

            var serialized = SerializeToArray(result);
            var proposal = ProtobufCodec.CreateRunProposal(completionId, serialized);
            lock (_gate)
            {
                WriteRunResult(proposal, completion);
                completion.TrySetResult(CompletionResult.Success(serialized));
            }

            await FlushAsync(ct).ConfigureAwait(false);
            Log.SideEffectExecuted(Logger, name, InvocationId);
            return result;
        }
        catch (Exception ex)
        {
            // Without a result the run settles here, so that nothing waits for it. Otherwise a no-op.
            // A cancellation counts as one only when the attempt is aborted: a timeout of the
            // closure's own code is an ordinary failure.
            if (ex is OperationCanceledException && ct.IsCancellationRequested)
                completion.TrySetCanceled(CancellationToken.None);
            else
                completion.Fail(ex is TerminalException ? ex : new RunWithoutResultException(ex));
            throw;
        }
        finally
        {
            EndRun(completion);
        }
    }

    private void EndRun(RunCompletion completion)
    {
        TaskCompletionSource? lastRunEnded;
        bool giveUpWaits;
        lock (_gate)
        {
            if (_lastRunEnded is not null)
            {
                completion.EndedLate = true;
                _suspension.Add(completion);
            }

            if (--_executingRuns > 0)
                return;
            lastRunEnded = _lastRunEnded;
            _lastRunEnded = null;
            giveUpWaits = _hostStopping && !_shut;
        }

        if (giveUpWaits)
            PoisonWaits();
        lastRunEnded?.TrySetResult();
    }

    /// <summary>
    ///     Waits, before the attempt suspends, for the runs that still execute. Another attempt would
    ///     execute them again. An abort ends the wait. A wait inside a run does not wait for that run.
    /// </summary>
    internal async Task UntilRunsEndAsync()
    {
        if (InsideRun.Value)
            return;

        while (true)
        {
            Task ended;
            lock (_gate)
            {
                if (_executingRuns == 0 || _runsGivenUp)
                    return;
                _lastRunEnded ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                ended = _lastRunEnded.Task;
            }

            await ended.ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Lets the attempt suspend while runs execute, because it is aborted or its connection is broken.
    ///     On AWS Lambda this happens shortly before the function times out, so the suspension still arrives.
    /// </summary>
    internal void GiveUpRuns()
    {
        TaskCompletionSource? lastRunEnded;
        lock (_gate)
        {
            _runsGivenUp = true;
            lastRunEnded = _lastRunEnded;
            _lastRunEnded = null;
        }

        lastRunEnded?.TrySetResult();
    }

    /// <summary>
    ///     Writes the result of a run and gives its wait the position of that result. The caller holds
    ///     the gate until the wait is settled, so that combinators see the results of concurrent runs
    ///     in the order the journal gets them.
    /// </summary>
    private void WriteRunResult(Gen.ProposeRunCompletionMessage proposal, CompletionSource completion)
    {
        // The suspension is decided, and it would not name this result.
        if (!_suspending)
            WriteCommand(MessageType.ProposeRunCompletion, proposal);
        completion.ArrivalOrder = _arrivals.Next();
    }

    // ------- Calls and sends -------
    //
    // Every entry point below — typed, untyped, and future — writes the same command and differs
    // only in how the request was serialized and what it does with the result, so they all funnel
    // through BeginCallAsync / SendCoreAsync.

    /// <summary>
    ///     CallCommand includes invocation_id_notification_idx (field 10).
    ///     The invocation-id notification gets its own completion id, which the SDK ignores for
    ///     request/response calls. The idempotency key, scope and limit key are written only when
    ///     the options carry them.
    /// </summary>
    private void WriteCallCommandMessage(string service, string handler, string? key, ReadOnlyMemory<byte> requestBytes,
        uint invocationIdNotificationIdx, uint completionId, in CallOptions options)
    {
        var msg = ProtobufCodec.CreateCallCommand(
            service, handler, key, requestBytes.Span, completionId, invocationIdNotificationIdx,
            options.IdempotencyKey, options.Scope, options.LimitKey);
        WriteCommand(MessageType.CallCommand, msg);
    }

    private void WriteSendCommandMessage(string service, string handler, string? key, ReadOnlyMemory<byte> requestBytes,
        in SendOptions options, uint notificationIdx)
    {
        var invokeTime = options.Delay is { } delay && delay > TimeSpan.Zero ? DelayEnd.Of(delay) : 0UL;
        var msg = ProtobufCodec.CreateSendCommand(
            service, handler, key, requestBytes.Span, invokeTime, options.IdempotencyKey, notificationIdx,
            options.Scope, options.LimitKey);
        WriteCommand(MessageType.OneWayCallCommand, msg);
    }

    /// <summary>
    ///     Allocates the completion slot the runtime delivers an outgoing call's invocation id to.
    ///     No wait is ever registered for it: the live notification is stored as an early result
    ///     by TryComplete and read back by <see cref="TryReadInvocationId" />, whereas a pending
    ///     registration would be poisoned on EOF and advertised in the SuspensionMessage,
    ///     triggering an immediate spurious resume of every parked call.
    /// </summary>
    private uint AllocateInvocationIdSlot()
    {
        return NextCompletionId();
    }

    /// <summary>
    ///     Reads the invocation id the runtime delivered for an outgoing call, or null while the
    ///     notification has not arrived. Peeks the slot <see cref="AllocateInvocationIdSlot" />
    ///     handed out rather than awaiting it, so reading neither blocks nor adds the slot to the
    ///     SuspensionMessage. Replayed notifications are already stored as early results, so a
    ///     resumed attempt reads the id its first attempt was given.
    /// </summary>
    internal string? TryReadInvocationId(uint notificationIndex)
    {
        if (!_completions.TryPeekResult((int)notificationIndex, out var result))
            return null;

        var id = result.StringValue ?? Encoding.UTF8.GetString(result.Value.Span);
        return string.IsNullOrEmpty(id) ? null : id;
    }

    /// <summary>
    ///     Writes the CallCommand for a live call and returns the source that resolves with its
    ///     result, plus the completion id it is registered under. <paramref name="requestBytes" />
    ///     must already be serialized: the shared serialization buffer is only valid until the
    ///     next Serialize call, and this copies it into the command before the first await.
    ///     <paramref name="invocationIdNotificationIdx" /> comes from
    ///     <see cref="AllocateInvocationIdSlot" />.
    /// </summary>
    private async ValueTask<(TaskCompletionSource<CompletionResult> Tcs, uint CompletionId)> BeginCallAsync(
        string service, string? key, string handler, ReadOnlyMemory<byte> requestBytes, CallOptions options,
        uint invocationIdNotificationIdx, CancellationToken ct)
    {
        var completionId = NextCompletionId();
        // Register journal entry and TCS before flush to prevent race with incoming notifications.
        _journal.Append(JournalEntry.Pending(JournalEntryType.Call));
        var tcs = _completions.GetOrRegister((int)completionId);

        WriteCallCommandMessage(service, handler, key, requestBytes, invocationIdNotificationIdx, completionId,
            options);

        await FlushAsync(ct).ConfigureAwait(false);

        return (tcs, completionId);
    }

    /// <summary>Awaits a live call started by <see cref="BeginCallAsync" /> and deserializes its result.</summary>
    private async ValueTask<TResponse> CallCoreAsync<TResponse>(string service, string? key, string handler,
        ReadOnlyMemory<byte> requestBytes, CallOptions options, CancellationToken ct)
    {
        using var activity = StartCallActivity(service, handler);

        var (tcs, completionId) =
            await BeginCallAsync(service, key, handler, requestBytes, options, AllocateInvocationIdSlot(), ct)
                .ConfigureAwait(false);

        Log.AwaitingCompletion(Logger, InvocationId, (int)completionId);
        var completion = await tcs.Task.ConfigureAwait(false);
        completion.ThrowIfFailure();
        return Deserialize<TResponse>(completion.Value);
    }

    /// <summary>Writes the OneWayCallCommand for a live send and awaits the target invocation id.</summary>
    private async ValueTask<InvocationHandle> SendCoreAsync(string service, string? key, string handler,
        ReadOnlyMemory<byte> requestBytes, SendOptions options, CancellationToken ct)
    {
        var invocationIdNotificationIdx = NextCompletionId();

        // Register journal entry and TCS before flush to prevent race with incoming notifications.
        _journal.Append(JournalEntry.Pending(JournalEntryType.OneWayCall));
        var tcs = _completions.GetOrRegister((int)invocationIdNotificationIdx);

        WriteSendCommandMessage(service, handler, key, requestBytes, options, invocationIdNotificationIdx);

        await FlushAsync(ct).ConfigureAwait(false);

        Log.AwaitingCompletion(Logger, InvocationId, (int)invocationIdNotificationIdx);
        var completion = await tcs.Task.ConfigureAwait(false);
        var invocationId = completion.StringValue ?? Encoding.UTF8.GetString(completion.Value.Span);
        return new InvocationHandle(invocationId);
    }

    /// <summary>
    ///     What a call or a send targets, as the journal records it. Neither the request payload
    ///     nor a delayed send's invoke time is part of it: the first is not compared on replay,
    ///     the second is read from the clock and differs on every attempt.
    /// </summary>
    private static CommandFields InvocationTarget(string service, string handler, string? key,
        string? scope, string? limitKey)
    {
        return new CommandFields
        {
            ServiceName = service,
            HandlerName = handler,
            Key = key,
            Scope = scope,
            LimitKey = limitKey
        };
    }

    /// <summary>Calls a handler, serializing the request as an untyped object.</summary>
    public ValueTask<TResponse> CallAsync<TResponse>(
        string service, string? key, string handler, object? request, CallOptions options, CancellationToken ct)
    {
        EnsureActive();
        FlowControl.Validate(options.Scope, options.LimitKey, nameof(options));
        FlowControl.ValidateVersion(options.Scope, options.LimitKey, NegotiatedVersion, nameof(options));
        MisplacedArgument.ValidateHandlerRequest(request, "Call<T>", key);

        if (State == InvocationState.Replaying)
            return HandlerWait.Of(ReplayResultAsync<TResponse>(JournalEntryType.Call,
                InvocationTarget(service, handler, key, options.Scope, options.LimitKey)), this);

        return HandlerWait.Of(CallCoreAsync<TResponse>(service, key, handler, SerializeObject(request), options, ct), this);
    }

    /// <summary>Calls a handler, serializing the request with its static type.</summary>
    public ValueTask<TResponse> CallAsync<TRequest, TResponse>(
        string service, string handler, TRequest request, string? key, CallOptions options, CancellationToken ct)
    {
        EnsureActive();
        FlowControl.Validate(options.Scope, options.LimitKey, nameof(options));
        FlowControl.ValidateVersion(options.Scope, options.LimitKey, NegotiatedVersion, nameof(options));
        MisplacedArgument.ValidateHandlerRequest(request, "Call<T>", key);

        if (State == InvocationState.Replaying)
            return HandlerWait.Of(ReplayResultAsync<TResponse>(JournalEntryType.Call,
                InvocationTarget(service, handler, key, options.Scope, options.LimitKey)), this);

        return HandlerWait.Of(CallCoreAsync<TResponse>(service, key, handler, Serialize(request), options, ct), this);
    }

    /// <summary>Starts an opt-in child activity for an outgoing call, tagged with the RPC target.</summary>
    private Activity? StartCallActivity(string service, string handler)
    {
        var activity = StartOperationActivity("restate.call");
        if (activity is not null)
        {
            activity.SetTag("rpc.service", service);
            activity.SetTag("rpc.method", handler);
        }

        return activity;
    }

    /// <summary>Sends a one-way invocation, serializing the request as an untyped object.</summary>
    public ValueTask<InvocationHandle> SendAsync(string service, string? key, string handler, object? request,
        SendOptions options, CancellationToken ct)
    {
        EnsureActive();
        FlowControl.Validate(options.Scope, options.LimitKey, nameof(options));
        FlowControl.ValidateVersion(options.Scope, options.LimitKey, NegotiatedVersion, nameof(options));
        MisplacedArgument.ValidateHandlerRequest(request, "Send", key);
        DelayEnd.ValidateHandlerDelay(options.Delay);

        if (State == InvocationState.Replaying)
            return HandlerWait.Of(ReplaySendAsync(InvocationTarget(service, handler, key, options.Scope, options.LimitKey)), this);

        return HandlerWait.Of(SendCoreAsync(service, key, handler, SerializeObject(request), options, ct), this);
    }

    /// <summary>Sends a one-way invocation, serializing the request with its static type.</summary>
    public ValueTask<InvocationHandle> SendAsync<TRequest>(
        string service, string handler, TRequest request, string? key, SendOptions options, CancellationToken ct)
    {
        EnsureActive();
        FlowControl.Validate(options.Scope, options.LimitKey, nameof(options));
        FlowControl.ValidateVersion(options.Scope, options.LimitKey, NegotiatedVersion, nameof(options));
        MisplacedArgument.ValidateHandlerRequest(request, "Send", key);
        DelayEnd.ValidateHandlerDelay(options.Delay);

        if (State == InvocationState.Replaying)
            return HandlerWait.Of(ReplaySendAsync(InvocationTarget(service, handler, key, options.Scope, options.LimitKey)), this);

        return HandlerWait.Of(SendCoreAsync(service, key, handler, Serialize(request), options, ct), this);
    }

    // ------- Non-blocking Call (CallFuture) -------

    /// <summary>
    ///     Starts a call whose result is awaited later, and hands back both halves the future
    ///     needs: the wait that resolves with the result, and the completion slot the runtime
    ///     delivers the called invocation's id to. The slot index is returned synchronously —
    ///     before the command is even flushed — so a future created lazily reports the same id
    ///     as one created eagerly. On replay it is read from the recorded CallCommand.
    /// </summary>
    public (ValueTask<TaskCompletionSource<CompletionResult>> Pending, uint InvocationIdIndex) CallFutureAsync(
        string service, string? key, string handler, object? request, CallOptions options, CancellationToken ct)
    {
        EnsureActive();
        FlowControl.Validate(options.Scope, options.LimitKey, nameof(options));
        FlowControl.ValidateVersion(options.Scope, options.LimitKey, NegotiatedVersion, nameof(options));
        MisplacedArgument.ValidateHandlerRequest(request, "CallFuture<T>", key);

        if (State == InvocationState.Replaying)
        {
            var replay = TakeReplayEntry(JournalEntryType.Call,
                InvocationTarget(service, handler, key, options.Scope, options.LimitKey));
            return (new ValueTask<TaskCompletionSource<CompletionResult>>(RegisterReplayCompletion(in replay)),
                ProtobufCodec.ParseCallInvocationIdIndex(replay.Result.Span));
        }

        var invocationIdNotificationIdx = AllocateInvocationIdSlot();
        return (BeginCallFutureAsync(service, key, handler, SerializeObject(request), options,
            invocationIdNotificationIdx, ct), invocationIdNotificationIdx);
    }

    private async ValueTask<TaskCompletionSource<CompletionResult>> BeginCallFutureAsync(string service, string? key,
        string handler, ReadOnlyMemory<byte> requestBytes, CallOptions options, uint invocationIdNotificationIdx,
        CancellationToken ct)
    {
        var (tcs, _) = await BeginCallAsync(service, key, handler, requestBytes, options,
            invocationIdNotificationIdx, ct).ConfigureAwait(false);
        return tcs;
    }

    // ------- Non-blocking Sleep (Timer) -------

    public ValueTask<TaskCompletionSource<CompletionResult>> SleepFutureAsync(TimeSpan duration, CancellationToken ct)
    {
        // Outside the async part, so the caller gets the exception and not a future it may never await.
        EnsureActive();
        DelayEnd.ValidateHandlerDelay(duration);
        return SleepFutureCoreAsync(duration, ct);
    }

    private async ValueTask<TaskCompletionSource<CompletionResult>> SleepFutureCoreAsync(TimeSpan duration,
        CancellationToken ct)
    {
        if (State == InvocationState.Replaying)
        {
            // A sleep is identified by its entry name, which this SDK never writes; the wake-up
            // time is read from the clock and never compared, so a replay at another time matches.
            var replay = TakeReplayEntry(JournalEntryType.Sleep, CommandFields.None);
            return RegisterReplayCompletion(in replay);
        }

        var wakeUpTime = DelayEnd.Of(duration);
        var completionId = NextCompletionId();

        // Register journal entry and TCS before flush to prevent race with incoming notifications.
        _journal.Append(JournalEntry.Pending(JournalEntryType.Sleep));
        var tcs = _completions.GetOrRegister((int)completionId);

        WriteCommand(MessageType.SleepCommand, ProtobufCodec.CreateSleepCommand(wakeUpTime, completionId));

        await FlushAsync(ct).ConfigureAwait(false);

        return tcs;
    }

    // ------- Attach / GetInvocationOutput -------

    public ValueTask<TResponse> AttachInvocationAsync<TResponse>(string invocationId, CancellationToken ct)
    {
        return HandlerWait.Of(AttachInvocationCoreAsync<TResponse>(invocationId, ct), this);
    }

    private async ValueTask<TResponse> AttachInvocationCoreAsync<TResponse>(string invocationId, CancellationToken ct)
    {
        EnsureActive();

        if (State == InvocationState.Replaying)
            return await ReplayResultAsync<TResponse>(JournalEntryType.AttachInvocation,
                new CommandFields { Target = invocationId }).ConfigureAwait(false);

        var completionId = NextCompletionId();

        // Register journal entry and TCS before flush to prevent race with incoming notifications.
        _journal.Append(JournalEntry.Pending(JournalEntryType.AttachInvocation));
        var tcs = _completions.GetOrRegister((int)completionId);

        WriteCommand(MessageType.AttachInvocationCommand,
            ProtobufCodec.CreateAttachInvocationCommand(invocationId, completionId));

        await FlushAsync(ct).ConfigureAwait(false);

        Log.AwaitingCompletion(Logger, InvocationId, (int)completionId);
        var completion = await tcs.Task.ConfigureAwait(false);
        completion.ThrowIfFailure();
        return Deserialize<TResponse>(completion.Value);
    }

    public ValueTask<TResponse?> GetInvocationOutputAsync<TResponse>(string invocationId, CancellationToken ct)
    {
        return HandlerWait.Of(GetInvocationOutputCoreAsync<TResponse>(invocationId, ct), this);
    }

    private async ValueTask<TResponse?> GetInvocationOutputCoreAsync<TResponse>(string invocationId, CancellationToken ct)
    {
        EnsureActive();

        if (State == InvocationState.Replaying)
        {
            var replay = TakeReplayEntry(JournalEntryType.GetInvocationOutput,
                new CommandFields { Target = invocationId });
            var replayCompletion = await AwaitReplayCompletionAsync(replay).ConfigureAwait(false);
            replayCompletion.ThrowIfFailure();
            return replayCompletion.Value.IsEmpty ? default : Deserialize<TResponse>(replayCompletion.Value);
        }

        var completionId = NextCompletionId();

        // Register journal entry and TCS before flush to prevent race with incoming notifications.
        _journal.Append(JournalEntry.Pending(JournalEntryType.GetInvocationOutput));
        var tcs = _completions.GetOrRegister((int)completionId);

        WriteCommand(MessageType.GetInvocationOutputCommand,
            ProtobufCodec.CreateGetInvocationOutputCommand(invocationId, completionId));

        await FlushAsync(ct).ConfigureAwait(false);

        Log.AwaitingCompletion(Logger, InvocationId, (int)completionId);
        var completion = await tcs.Task.ConfigureAwait(false);
        completion.ThrowIfFailure();
        // Void/empty completion means not yet completed — return default
        if (completion.Value.IsEmpty) return default;
        return Deserialize<TResponse>(completion.Value);
    }

    // ------- State -------

    // An entry name is observability only: it is written to the command so the journal and the
    // UI can label the entry, and is deliberately not part of CommandFields, so renaming a state
    // operation between attempts is not a journal mismatch.

    public ValueTask<T?> GetStateAsync<T>(string key, string? entryName, CancellationToken ct)
    {
        return HandlerWait.Of(GetStateCoreAsync<T>(key, entryName, ct), this);
    }

    private async ValueTask<T?> GetStateCoreAsync<T>(string key, string? entryName, CancellationToken ct)
    {
        EnsureActive();

        if (State == InvocationState.Replaying)
        {
            var replay = TakeReplayEntry(JournalEntryType.GetState, new CommandFields { Key = key });
            if (replay.CommandType == MessageType.GetEagerStateCommand)
            {
                // Eager-state commands embed the result in the command payload itself.
                var eagerValue = ProtobufCodec.ParseEagerStateValue(replay.Result.Span);
                return eagerValue is { IsEmpty: false } value ? Deserialize<T>(value) : default;
            }

            var replayCompletion = await AwaitReplayCompletionAsync(replay).ConfigureAwait(false);
            replayCompletion.ThrowIfFailure();
            return replayCompletion.Value.IsEmpty ? default : Deserialize<T>(replayCompletion.Value);
        }

        // Eager path: the value is locally known — present in the state map, or absent from a
        // complete map (absence is then definitive). The read is journaled as a
        // GetEagerStateCommand with the result embedded; like SetState it needs no flush.
        if (_initialState is not null && _initialState.TryGetValue(key, out var eager))
        {
            WriteCommand(MessageType.GetEagerStateCommand,
                ProtobufCodec.CreateGetEagerStateCommand(key, eager, entryName));
            _journal.Append(JournalEntry.Completed(JournalEntryType.GetState, ReadOnlyMemory<byte>.Empty, key));
            return eager.Length > 0 ? Deserialize<T>(eager) : default;
        }

        if (!_stateIsPartial)
        {
            WriteCommand(MessageType.GetEagerStateCommand,
                ProtobufCodec.CreateGetEagerStateCommand(key, null, entryName));
            _journal.Append(JournalEntry.Completed(JournalEntryType.GetState, ReadOnlyMemory<byte>.Empty, key));
            return default;
        }

        // Lazy path: the state map is partial and does not contain the key — only the
        // runtime knows whether it exists.
        var completionId = NextCompletionId();

        // Register journal entry and TCS before flush to prevent race with incoming notifications.
        _journal.Append(JournalEntry.Pending(JournalEntryType.GetState, key));
        var tcs = _completions.GetOrRegister((int)completionId);

        WriteCommand(MessageType.GetLazyStateCommand,
            ProtobufCodec.CreateGetStateCommand(key, completionId, entryName));

        await FlushAsync(ct).ConfigureAwait(false);

        Log.AwaitingCompletion(Logger, InvocationId, (int)completionId);
        var completion = await tcs.Task.ConfigureAwait(false);
        completion.ThrowIfFailure();
        return completion.Value.IsEmpty ? default : Deserialize<T>(completion.Value);
    }

    // State mutation commands are written without a flush. The next wait or operation flushes them.
    public void SetState<T>(string key, T value, string? entryName = null)
    {
        EnsureActive();

        if (State == InvocationState.Replaying)
        {
            AdvanceReplayIndex(JournalEntryType.SetState, new CommandFields { Key = key });
            return;
        }

        var serialized = Serialize(value);

        WriteCommand(MessageType.SetStateCommand, ProtobufCodec.CreateSetStateCommand(key, serialized.Span, entryName));

        _journal.Append(JournalEntry.Completed(JournalEntryType.SetState, ReadOnlyMemory<byte>.Empty, key));

        _initialState ??= new Dictionary<string, ReadOnlyMemory<byte>>(4);
        _initialState[key] = CopyToPooled(serialized);
    }

    public void ClearState(string key, string? entryName = null)
    {
        EnsureActive();

        if (State == InvocationState.Replaying)
        {
            AdvanceReplayIndex(JournalEntryType.ClearState, new CommandFields { Key = key });
            return;
        }

        WriteCommand(MessageType.ClearStateCommand, ProtobufCodec.CreateClearStateCommand(key, entryName));

        _journal.Append(JournalEntry.Completed(JournalEntryType.ClearState, ReadOnlyMemory<byte>.Empty, key));

        _initialState?.Remove(key);
    }

    public void ClearAllState(string? entryName = null)
    {
        EnsureActive();

        if (State == InvocationState.Replaying)
        {
            AdvanceReplayIndex(JournalEntryType.ClearAllState, CommandFields.None);
            return;
        }

        WriteCommand(MessageType.ClearAllStateCommand, ProtobufCodec.CreateClearAllStateCommand(entryName));
        _journal.Append(JournalEntry.Completed(JournalEntryType.ClearAllState, ReadOnlyMemory<byte>.Empty));

        // After clearing everything, the (empty) local view is definitively complete —
        // subsequent reads can resolve eagerly even if the StartMessage map was partial.
        _initialState?.Clear();
        _stateIsPartial = false;
    }

    public ValueTask<string[]> GetStateKeysAsync(string? entryName, CancellationToken ct)
    {
        return HandlerWait.Of(GetStateKeysCoreAsync(entryName, ct), this);
    }

    private async ValueTask<string[]> GetStateKeysCoreAsync(string? entryName, CancellationToken ct)
    {
        EnsureActive();

        if (State == InvocationState.Replaying)
        {
            var replay = TakeReplayEntry(JournalEntryType.GetStateKeys, CommandFields.None);
            if (replay.CommandType == MessageType.GetEagerStateKeysCommand)
            {
                // Eager-state-keys commands embed the result in the command payload itself.
                return ProtobufCodec.ParseEagerStateKeys(replay.Result.Span);
            }

            var replayCompletion = await AwaitReplayCompletionAsync(replay).ConfigureAwait(false);
            replayCompletion.ThrowIfFailure();
            return DeserializeStateKeys(replayCompletion.Value);
        }

        // Eager path: a complete local view knows the full key set. The read is journaled as a
        // GetEagerStateKeysCommand with the keys embedded; like SetState it needs no flush.
        if (!_stateIsPartial)
        {
            string[] localKeys;
            if (_initialState is { Count: > 0 })
            {
                localKeys = new string[_initialState.Count];
                _initialState.Keys.CopyTo(localKeys, 0);
            }
            else
            {
                localKeys = [];
            }

            WriteCommand(MessageType.GetEagerStateKeysCommand,
                ProtobufCodec.CreateGetEagerStateKeysCommand(localKeys, entryName));
            _journal.Append(JournalEntry.Completed(JournalEntryType.GetStateKeys, ReadOnlyMemory<byte>.Empty));
            return localKeys;
        }

        var completionId = NextCompletionId();

        // Register journal entry and TCS before flush to prevent race with incoming notifications.
        _journal.Append(JournalEntry.Pending(JournalEntryType.GetStateKeys));
        var tcs = _completions.GetOrRegister((int)completionId);

        WriteCommand(MessageType.GetLazyStateKeysCommand,
            ProtobufCodec.CreateGetStateKeysCommand(completionId, entryName));

        await FlushAsync(ct).ConfigureAwait(false);

        Log.AwaitingCompletion(Logger, InvocationId, (int)completionId);
        var completion = await tcs.Task.ConfigureAwait(false);
        completion.ThrowIfFailure();
        return DeserializeStateKeys(completion.Value);
    }

    /// <summary>Reads what <see cref="ProtobufCodec.ParseCompletionNotification" /> made of the keys.</summary>
    private static string[] DeserializeStateKeys(ReadOnlyMemory<byte> json)
    {
        return json.IsEmpty ? [] : JsonSerializer.Deserialize(json.Span, SdkJsonContext.Default.StringArray) ?? [];
    }

    // ------- Sleep -------

    public ValueTask SleepAsync(TimeSpan duration, CancellationToken ct)
    {
        return HandlerWait.OfVoid(SleepCoreAsync(duration, ct), this);
    }

    private async ValueTask<bool> SleepCoreAsync(TimeSpan duration, CancellationToken ct)
    {
        EnsureActive();
        DelayEnd.ValidateHandlerDelay(duration);

        if (State == InvocationState.Replaying)
        {
            // A sleep is identified by its entry name, which this SDK never writes; the wake-up
            // time is read from the clock and never compared, so a replay at another time matches.
            var replay = TakeReplayEntry(JournalEntryType.Sleep, CommandFields.None);
            _ = await AwaitReplayCompletionAsync(replay).ConfigureAwait(false);
            return true;
        }

        using var activity = StartOperationActivity("restate.sleep");
        activity?.SetTag("restate.sleep.duration_ms", duration.TotalMilliseconds);

        var wakeUpTime = DelayEnd.Of(duration);
        var completionId = NextCompletionId();

        // Register journal entry and TCS before flush to prevent race with incoming notifications.
        _journal.Append(JournalEntry.Pending(JournalEntryType.Sleep));
        var tcs = _completions.GetOrRegister((int)completionId);

        WriteCommand(MessageType.SleepCommand, ProtobufCodec.CreateSleepCommand(wakeUpTime, completionId));

        await FlushAsync(ct).ConfigureAwait(false);

        Log.AwaitingCompletion(Logger, InvocationId, (int)completionId);
        await tcs.Task.ConfigureAwait(false);
        return true;
    }

    // ------- Signals and awakeables -------
    //
    // Both wait for a SignalNotification (type 0xFBFF) and neither writes a command: awaiting is
    // a local registration. An unnamed signal is addressed by an index allocated from
    // FirstUserSignalIndex, which is the same allocator awakeables use — an awakeable is an
    // unnamed signal plus the opaque id that addresses it. A named signal is addressed by name,
    // so it needs no id and no index.

    /// <summary>
    ///     Registers a wait on the next unnamed signal index. The index is allocated from the
    ///     single user-signal counter shared with awakeables, so the two never collide.
    /// </summary>
    public (int Index, TaskCompletionSource<CompletionResult> Tcs) RegisterSignal()
    {
        EnsureActive();

        // Allocate the next signal index (separate from journal indices)
        var signalIndex = _nextSignalIndex++;
        return (signalIndex, _signalCompletions.GetOrRegister(signalIndex));
    }

    /// <summary>
    ///     Registers a wait on the named signal. Awaiting the same name twice returns the same
    ///     wait, and a notification replayed ahead of the handler resolves it immediately.
    /// </summary>
    public TaskCompletionSource<CompletionResult> RegisterSignal(string name)
    {
        EnsureActive();
        ArgumentException.ThrowIfNullOrEmpty(name);

        return _namedSignals.GetOrRegister(name);
    }

    /// <summary>
    ///     Creates an awakeable: an unnamed signal plus the id an external system uses to
    ///     resolve it. This is purely a local operation — no command is sent to the server.
    /// </summary>
    public (string Id, TaskCompletionSource<CompletionResult> Tcs) Awakeable()
    {
        var (signalIndex, tcs) = RegisterSignal();
        return (BuildAwakeableId(signalIndex), tcs);
    }

    /// <summary>
    ///     Builds an awakeable ID in the signal format:
    ///     "sign_1" + Base64UrlSafe(rawInvocationId + BigEndian32(signalIndex))
    ///     Uses System.Buffers.Text.Base64Url for single-allocation encoding (no intermediate strings).
    /// </summary>
    private string BuildAwakeableId(int signalIndex)
    {
        var rawId = RawInvocationId;
        var bufferLength = rawId.Length + 4;
        Span<byte> byteBuffer = bufferLength <= 256 ? stackalloc byte[bufferLength] : new byte[bufferLength];
        rawId.CopyTo(byteBuffer);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(byteBuffer[rawId.Length..], (uint)signalIndex);

        Span<char> charBuffer = stackalloc char[6 + System.Buffers.Text.Base64Url.GetEncodedLength(bufferLength)];
        "sign_1".CopyTo(charBuffer);
        System.Buffers.Text.Base64Url.EncodeToChars(byteBuffer, charBuffer[6..], out _, out int charsWritten);
        return new string(charBuffer[..(6 + charsWritten)]);
    }

    public void ResolveAwakeable(string id, ReadOnlyMemory<byte> payload)
    {
        EnsureActive();

        if (State == InvocationState.Replaying)
        {
            AdvanceReplayIndex(JournalEntryType.CompleteAwakeable, new CommandFields { Target = id });
            return;
        }

        WriteCommand(MessageType.CompleteAwakeableCommand,
            ProtobufCodec.CreateCompleteAwakeableSuccess(id, payload.Span));

        _journal.Append(JournalEntry.Completed(JournalEntryType.CompleteAwakeable, ReadOnlyMemory<byte>.Empty));
    }

    public void RejectAwakeable(string id, string reason)
    {
        EnsureActive();

        if (State == InvocationState.Replaying)
        {
            AdvanceReplayIndex(JournalEntryType.CompleteAwakeable, new CommandFields { Target = id });
            return;
        }

        WriteCommand(MessageType.CompleteAwakeableCommand,
            ProtobufCodec.CreateCompleteAwakeableFailure(id, 500, reason));

        _journal.Append(JournalEntry.Completed(JournalEntryType.CompleteAwakeable, ReadOnlyMemory<byte>.Empty));
    }

    // ------- Promises -------

    public ValueTask<T> GetPromiseAsync<T>(string name, CancellationToken ct)
    {
        return HandlerWait.Of(GetPromiseCoreAsync<T>(name, ct), this);
    }

    private async ValueTask<T> GetPromiseCoreAsync<T>(string name, CancellationToken ct)
    {
        EnsureActive();

        if (State == InvocationState.Replaying)
            return await ReplayResultAsync<T>(JournalEntryType.GetPromise,
                new CommandFields { Key = name }).ConfigureAwait(false);

        var completionId = NextCompletionId();

        // Register journal entry and TCS before flush to prevent race with incoming notifications.
        _journal.Append(JournalEntry.Pending(JournalEntryType.GetPromise, name));
        var tcs = _completions.GetOrRegister((int)completionId);

        WriteCommand(MessageType.GetPromiseCommand, ProtobufCodec.CreateGetPromiseCommand(name, completionId));

        await FlushAsync(ct).ConfigureAwait(false);

        Log.AwaitingCompletion(Logger, InvocationId, (int)completionId);
        var completion = await tcs.Task.ConfigureAwait(false);
        completion.ThrowIfFailure();
        return Deserialize<T>(completion.Value);
    }

    public ValueTask<T?> PeekPromiseAsync<T>(string name, CancellationToken ct)
    {
        return HandlerWait.Of(PeekPromiseCoreAsync<T>(name, ct), this);
    }

    private async ValueTask<T?> PeekPromiseCoreAsync<T>(string name, CancellationToken ct)
    {
        EnsureActive();

        if (State == InvocationState.Replaying)
        {
            var replay = TakeReplayEntry(JournalEntryType.PeekPromise, new CommandFields { Key = name });
            var replayCompletion = await AwaitReplayCompletionAsync(replay).ConfigureAwait(false);
            return replayCompletion.Value.IsEmpty ? default : Deserialize<T>(replayCompletion.Value);
        }

        var completionId = NextCompletionId();

        // Register journal entry and TCS before flush to prevent race with incoming notifications.
        _journal.Append(JournalEntry.Pending(JournalEntryType.PeekPromise, name));
        var tcs = _completions.GetOrRegister((int)completionId);

        WriteCommand(MessageType.PeekPromiseCommand, ProtobufCodec.CreatePeekPromiseCommand(name, completionId));

        await FlushAsync(ct).ConfigureAwait(false);

        Log.AwaitingCompletion(Logger, InvocationId, (int)completionId);
        var completion = await tcs.Task.ConfigureAwait(false);
        return completion.Value.IsEmpty ? default : Deserialize<T>(completion.Value);
    }

    public void ResolvePromise<T>(string name, T payload)
    {
        EnsureActive();

        if (State == InvocationState.Replaying)
        {
            AdvanceReplayIndex(JournalEntryType.CompletePromise, new CommandFields { Key = name });
            return;
        }

        var serialized = Serialize(payload);
        var completionId = NextCompletionId();

        WriteCommand(MessageType.CompletePromiseCommand,
            ProtobufCodec.CreateCompletePromiseSuccess(name, serialized.Span, completionId));

        _journal.Append(JournalEntry.Completed(JournalEntryType.CompletePromise, ReadOnlyMemory<byte>.Empty, name));
    }

    public void RejectPromise(string name, string reason)
    {
        EnsureActive();

        if (State == InvocationState.Replaying)
        {
            AdvanceReplayIndex(JournalEntryType.CompletePromise, new CommandFields { Key = name });
            return;
        }

        var completionId = NextCompletionId();

        WriteCommand(MessageType.CompletePromiseCommand,
            ProtobufCodec.CreateCompletePromiseFailure(name, 500, reason, completionId));

        _journal.Append(JournalEntry.Completed(JournalEntryType.CompletePromise, ReadOnlyMemory<byte>.Empty, name));
    }

    // ------- Cancel invocation -------

    public async ValueTask CancelInvocationAsync(string targetInvocationId, CancellationToken ct)
    {
        EnsureActive();

        if (State == InvocationState.Replaying)
        {
            AdvanceReplayIndex(JournalEntryType.SendSignal,
                new CommandFields { Target = targetInvocationId, SignalIndex = (uint)CancelSignalIndex });
            return;
        }

        var msg = ProtobufCodec.CreateCancelInvocationCommand(targetInvocationId);
        WriteCommand(MessageType.SendSignalCommand, msg);

        _journal.Append(JournalEntry.Completed(JournalEntryType.SendSignal, ReadOnlyMemory<byte>.Empty));

        await FlushAsync(ct).ConfigureAwait(false);

        Log.CancellingInvocation(Logger, InvocationId, targetInvocationId);
    }

    // ------- Resolving signals on other invocations -------
    //
    // Both directions are journaled SendSignalCommands, so a replayed attempt re-traverses them
    // without sending the signal twice.

    /// <summary>Resolves a signal on another invocation with a serialized value.</summary>
    public ValueTask ResolveSignalAsync(string targetInvocationId, string? name, uint? index,
        ReadOnlyMemory<byte> value, CancellationToken ct)
    {
        EnsureActive();

        if (State == InvocationState.Replaying)
        {
            AdvanceReplayIndex(JournalEntryType.SendSignal,
                new CommandFields
                {
                    Target = targetInvocationId,
                    SignalName = name,
                    // The live path addresses the signal by name when it has one, index otherwise.
                    SignalIndex = name is null ? index : null
                });
            return ValueTask.CompletedTask;
        }

        return SendSignalAsync(
            ProtobufCodec.CreateResolveSignalCommand(targetInvocationId, name, index, value.Span), ct);
    }

    /// <summary>
    ///     Rejects a signal on another invocation: the awaiting handler sees a terminal failure
    ///     carrying <paramref name="reason" />.
    /// </summary>
    public ValueTask RejectSignalAsync(string targetInvocationId, string? name, uint? index, string reason,
        ushort code, CancellationToken ct)
    {
        EnsureActive();

        if (State == InvocationState.Replaying)
        {
            AdvanceReplayIndex(JournalEntryType.SendSignal,
                new CommandFields
                {
                    Target = targetInvocationId,
                    SignalName = name,
                    // The live path addresses the signal by name when it has one, index otherwise.
                    SignalIndex = name is null ? index : null
                });
            return ValueTask.CompletedTask;
        }

        return SendSignalAsync(
            ProtobufCodec.CreateRejectSignalCommand(targetInvocationId, name, index, code, reason), ct);
    }

    private async ValueTask SendSignalAsync(Gen.SendSignalCommandMessage msg, CancellationToken ct)
    {
        WriteCommand(MessageType.SendSignalCommand, msg);
        _journal.Append(JournalEntry.Completed(JournalEntryType.SendSignal, ReadOnlyMemory<byte>.Empty));
        await FlushAsync(ct).ConfigureAwait(false);
    }

    // ------- Output / Error -------

    /// <summary>
    ///     Completes the invocation. OutputCommand always sets the Value oneof, even for empty
    ///     content (void handlers).
    /// </summary>
    public async ValueTask CompleteAsync(ReadOnlyMemory<byte> output, CancellationToken ct)
    {
        EnsureActive();

        // Set Closed BEFORE flushing to prevent re-entry if FlushAsync throws.
        State = InvocationState.Closed;

        await WriteLastAsync(MessageType.OutputCommand, ProtobufCodec.CreateOutputCommand(output.Span), ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    ///     Sends a terminal failure as an OutputCommand with the failure oneof.
    ///     Restate treats this as non-retryable — the invocation fails permanently.
    /// </summary>
    public async ValueTask FailTerminalAsync(ushort code, string message, CancellationToken ct)
    {
        if (State is InvocationState.Closed or InvocationState.Suspended)
            return;

        State = InvocationState.Closed;

        await WriteLastAsync(MessageType.OutputCommand, ProtobufCodec.CreateOutputFailure(code, message), ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    ///     Sends a transient error as an ErrorMessage with the default
    ///     <see cref="Gen.ErrorBehavior.Retry" /> behavior — the invocation will be retried.
    /// </summary>
    public ValueTask FailAsync(ushort code, string message, CancellationToken ct)
    {
        return FailAsync(code, message, Gen.ErrorBehavior.Retry, ct);
    }

    /// <summary>
    ///     Sends an error as an ErrorMessage. <paramref name="behavior" /> (V7, field 9) tells the
    ///     runtime what to do with the failed invocation; <see cref="Gen.ErrorBehavior.Retry" /> is
    ///     wire value 0 (not serialized) and matches the semantics of every previous protocol
    ///     version, so it is always safe to send.
    /// </summary>
    public ValueTask FailAsync(ushort code, string message, Gen.ErrorBehavior behavior, CancellationToken ct)
    {
        return FailAsync(code, message, behavior, null, ct);
    }

    /// <summary>
    ///     Sends an error as an ErrorMessage, naming the journal command the failure belongs to.
    ///     <paramref name="relatedCommandIndex" /> (field 4) points the runtime's error report at
    ///     that command; it is left unset when the failure belongs to no particular command.
    /// </summary>
    public async ValueTask FailAsync(ushort code, string message, Gen.ErrorBehavior behavior,
        uint? relatedCommandIndex, CancellationToken ct)
    {
        if (State is InvocationState.Closed or InvocationState.Suspended)
            return;

        State = InvocationState.Closed;

        await WriteLastAsync(MessageType.Error,
            ProtobufCodec.CreateErrorMessage(code, message, behavior, relatedCommandIndex), ct).ConfigureAwait(false);
    }

    // ------- Suspension -------

    /// <summary>
    ///     Suspends the invocation: writes a SuspensionMessage listing every pending completion
    ///     id and signal index so the runtime can resume the invocation once one of them is
    ///     resolvable. The wire encoding is version-dependent: V5/V6 use the legacy
    ///     <c>waiting_completions</c>/<c>waiting_signals</c> lists, V7 wraps the same ids in an
    ///     <c>awaiting_on</c> Future (flat FIRST_COMPLETED leaf — conservative: a spurious resume
    ///     replays and re-suspends, but a wake-up is never missed). SuspensionMessage is terminal
    ///     on its own — no End frame follows. If nothing is pending, the protocol's "at least one
    ///     element" requirement cannot be met and the invocation fails retryably instead.
    /// </summary>
    public async ValueTask SuspendAsync(CancellationToken ct)
    {
        if (State is InvocationState.Closed or InvocationState.Suspended)
            return;

        var completionIds = _completions.CollectPendingIds();
        Exception? missingResult = null;
        lock (_gate)
        {
            _suspending = true;
            foreach (var run in _suspension.Runs)
            {
                missingResult ??= run.MissingResult;
                // The result is stored already, so Restate starts the next attempt at once. That cannot go
                // on forever: this attempt stored it, so the next one replays it.
                if (run.Wakes)
                    completionIds.Add(run.Id);
            }
        }

        if (missingResult is not null)
        {
            // Restate has no result to wait for, so only a retry executes the run again.
            await FailAsync(500, missingResult.Message, ct).ConfigureAwait(false);
            return;
        }

        completionIds.Sort();
        var signalIds = _signalCompletions.CollectPendingIds();
        var namedSignals = _namedSignals.CollectPendingIds();

        if (completionIds.Count == 0 && signalIds.Count == 0 && namedSignals.Count == 0)
        {
            await FailAsync(500,
                "Input stream closed but no durable operation is pending — nothing to suspend on",
                ct).ConfigureAwait(false);
            return;
        }

        // Set Suspended BEFORE flushing to prevent re-entry if FlushAsync throws.
        State = InvocationState.Suspended;

        Log.InvocationSuspended(Logger, InvocationId, completionIds.Count, signalIds.Count + namedSignals.Count);

        // The runtime resumes a suspended invocation only for something it waits on, so without
        // the built-in CANCEL signal a cancel would do nothing until another result arrives. No
        // check for an earlier cancel is needed: it fails every wait, leaving nothing to suspend on.
        signalIds.Insert(0, CancelSignalIndex);

        await WriteLastAsync(MessageType.Suspension,
            ProtobufCodec.CreateSuspensionMessage(NegotiatedVersion, completionIds, signalIds, namedSignals), ct)
            .ConfigureAwait(false);
    }
}
