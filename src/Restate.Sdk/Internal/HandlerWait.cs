using System.Threading.Tasks.Sources;
using Restate.Sdk.Internal.StateMachine;

namespace Restate.Sdk.Internal;

/// <summary>
///     Hands an operation to the handler such that a <see cref="SuspensionException" /> is recorded
///     when the handler receives it. The operation itself can fail earlier, or without anybody
///     awaiting it, and then the attempt goes on. The handler receives it once no <c>RunAsync</c>
///     executes any more. When the handler has to wait, the invocation is told, so that it sends what the
///     handler wrote before.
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
            : new ValueTask<T>(new HandlerWait<T>(HoldSuspension(operation).Observed(), invocation), 0);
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
            : new ValueTask(new HandlerWait<bool>(HoldSuspension(operation.AsTask()).Observed(), invocation), 0);
    }

    private static async Task<T> HoldSuspension<T>(Task<T> operation)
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
    public T GetResult(short token)
    {
        try
        {
            return operation.GetAwaiter().GetResult();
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
        return StatusOf(operation);
    }

    public void OnCompleted(Action<object?> continuation, object? state, short token,
        ValueTaskSourceOnCompletedFlags flags)
    {
        invocation?.BeginWait();
        ContinueWith(operation, continuation, state, flags, invocation);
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
