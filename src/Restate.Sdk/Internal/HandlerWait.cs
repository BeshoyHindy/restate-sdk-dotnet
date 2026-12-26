using System.Threading.Tasks.Sources;
using Restate.Sdk.Internal.Journal;
using Restate.Sdk.Internal.StateMachine;

namespace Restate.Sdk.Internal;

/// <summary>
///     Hands an operation to the handler such that a <see cref="SuspensionException" /> is recorded
///     when the handler receives it. The operation itself can fail earlier, or without anybody
///     awaiting it, and then the attempt goes on. The handler receives it once no step
///     executes any more. When the handler has to wait, the invocation is told, so
///     that it sends what the handler wrote before.
/// </summary>
internal static class HandlerWait
{
    public static ValueTask<T> Of<T>(ValueTask<T> operation, InvocationStateMachine? invocation = null)
    {
        return operation.IsCompletedSuccessfully ? operation : Of(operation.AsTask(), invocation);
    }

    public static ValueTask<T> Of<T>(Task<T> operation, InvocationStateMachine? invocation = null)
    {
        return operation.IsCompletedSuccessfully
            ? new ValueTask<T>(operation)
            : new ValueTask<T>(new HandlerWait<T>(operation.Observed(), invocation), 0);
    }

    /// <summary>Hands out the result of a typed future as an object.</summary>
    public static ValueTask<object?> Untyped<T>(ValueTask<T> operation)
    {
        return Of(Box(operation));

        static async ValueTask<object?> Box(ValueTask<T> operation)
        {
            return await operation.ConfigureAwait(false);
        }
    }

    public static ValueTask OfVoid(ValueTask<bool> operation, InvocationStateMachine invocation)
    {
        return operation.IsCompletedSuccessfully
            ? ValueTask.CompletedTask
            : new ValueTask(new HandlerWait<bool>(operation.AsTask().Observed(), invocation), 0);
    }

    /// <summary>Holds a suspension back until the steps have ended, except the step that awaits the operation.</summary>
    internal static async Task<T> HoldSuspension<T>(Task<T> operation)
    {
        try
        {
            return await operation.ConfigureAwait(false);
        }
        catch (SuspensionException suspension)
        {
            await suspension.UntilRunsEndAsync().ConfigureAwait(false);
            throw;
        }
    }
}

/// <inheritdoc cref="HandlerWait" />
internal sealed class HandlerWait<T>(Task<T> operation, InvocationStateMachine? invocation)
    : IValueTaskSource<T>, IValueTaskSource
{
    private Task<T>? _held;

    // Created by the await, not with the operation: a step can await what the handler started before it.
    private Task<T> Held => _held ??= HandlerWait.HoldSuspension(operation).Observed();

    public T GetResult(short token)
    {
        try
        {
            return Held.GetAwaiter().GetResult();
        }
        catch (SuspensionException suspension)
        {
            suspension.Tell();
            throw;
        }
    }

    void IValueTaskSource.GetResult(short token)
    {
        GetResult(token);
    }

    public ValueTaskSourceStatus GetStatus(short token)
    {
        return StatusOf(Held);
    }

    public void OnCompleted(Action<object?> continuation, object? state, short token,
        ValueTaskSourceOnCompletedFlags flags)
    {
        invocation?.BeginWait();
        ContinueWith(Held, continuation, state, flags, invocation);
    }

    internal static ValueTaskSourceStatus StatusOf(Task<T> task)
    {
        if (!task.IsCompleted) return ValueTaskSourceStatus.Pending;
        if (task.IsCanceled) return ValueTaskSourceStatus.Canceled;
        return task.IsFaulted ? ValueTaskSourceStatus.Faulted : ValueTaskSourceStatus.Succeeded;
    }

    /// <summary>
    ///     Registers a continuation with the capture the awaiter asked for, so awaiting the source
    ///     behaves exactly as awaiting the task behind it.
    /// </summary>
    internal static void ContinueWith(Task<T> task, Action<object?> continuation, object? state,
        ValueTaskSourceOnCompletedFlags flags, InvocationStateMachine? invocation = null)
    {
        var awaiter = task
            .ConfigureAwait((flags & ValueTaskSourceOnCompletedFlags.UseSchedulingContext) != 0)
            .GetAwaiter();
        if ((flags & ValueTaskSourceOnCompletedFlags.FlowExecutionContext) != 0)
            awaiter.OnCompleted(Continue);
        else
            awaiter.UnsafeOnCompleted(Continue);

        void Continue()
        {
            invocation?.EndWait();
            continuation(state);
        }
    }
}

/// <summary>
///     Hands the result of a <c>Run</c> to the handler and records that the handler asks for it, so that a
///     suspension knows whether the handler can go on from it.
/// </summary>
internal sealed class RunWait<T>(RunCompletion completion, Task<T> execution, InvocationStateMachine invocation) : IValueTaskSource<T>, IValueTaskSource
{
    public ValueTaskSourceStatus GetStatus(short token)
    {
        completion.Use();
        return HandlerWait<T>.StatusOf(execution);
    }

    public void OnCompleted(Action<object?> continuation, object? state, short token,
        ValueTaskSourceOnCompletedFlags flags)
    {
        invocation.BeginWait();
        HandlerWait<T>.ContinueWith(execution, continuation, state, flags, invocation);
    }

    public T GetResult(short token)
    {
        return execution.GetAwaiter().GetResult();
    }

    void IValueTaskSource.GetResult(short token)
    {
        GetResult(token);
    }
}
