using Microsoft.Extensions.Logging;
using Restate.Sdk.Internal.Journal;
using Restate.Sdk.Internal.Serde;
using Restate.Sdk.Internal.StateMachine;

namespace Restate.Sdk.Internal.Context;

internal sealed class DefaultContext : Restate.Sdk.Context
{
    // A rejected signal reaches the awaiting handler as a terminal failure. 500 is what the
    // ingress uses for a rejected awakeable, and what RejectAwakeable already sends.
    private const ushort SignalRejectionCode = 500;

    private readonly ILogger _logger;
    private readonly InvocationStateMachine _stateMachine;
    private DurableConsole? _console;
    private DurableRandom? _random;

    public DefaultContext(InvocationStateMachine stateMachine, ILogger logger, CancellationToken ct)
    {
        _stateMachine = stateMachine;
        _logger = logger;
        Aborted = ct;
    }

    public override string InvocationId => _stateMachine.InvocationId;

    // The replay-aware, invocation-scoped logger created by InvocationHandler.
    public override ILogger Logger => _logger;

    public override DurableRandom Random => _random ??= new DurableRandom(_stateMachine.RandomSeed);

    public override DurableConsole Console => _console ??= new DurableConsole(() => _stateMachine.IsReplaying);
    public override IReadOnlyDictionary<string, string> Headers => _stateMachine.Headers;
    public override CancellationToken Aborted { get; }

    public override ValueTask<DateTimeOffset> Now()
    {
        return _stateMachine.RunAsync("__restate_now", static () => Task.FromResult(DateTimeOffset.UtcNow), Aborted);
    }

    public override ValueTask<T> Run<T>(string name, Func<Task<T>> action)
    {
        return _stateMachine.RunAsync(name, action, Aborted);
    }

    public override ValueTask Run(string name, Func<Task> action)
    {
        return _stateMachine.RunAsync(name, action, Aborted);
    }

    public override ValueTask<T> Run<T>(string name, Func<T> action)
    {
        return _stateMachine.RunSync(name, action, Aborted);
    }

    public override ValueTask<T> Run<T>(string name, Func<IRunContext, Task<T>> action)
    {
        var runCtx = new RunContext(Aborted, _logger);
        return _stateMachine.RunAsync(name, () => action(runCtx), Aborted);
    }

    public override ValueTask Run(string name, Func<IRunContext, Task> action)
    {
        var runCtx = new RunContext(Aborted, _logger);
        return _stateMachine.RunAsync(name, () => action(runCtx), Aborted);
    }

    public override ValueTask<T> Run<T>(string name, Func<Task<T>> action, RetryPolicy retryPolicy)
    {
        return _stateMachine.RunAsync(name, action, Aborted, retryPolicy);
    }

    public override ValueTask Run(string name, Func<Task> action, RetryPolicy retryPolicy)
    {
        return _stateMachine.RunAsync(name, action, Aborted, retryPolicy);
    }

    public override ValueTask<T> Run<T>(string name, Func<T> action, RetryPolicy retryPolicy)
    {
        return _stateMachine.RunAsync(name, () => Task.FromResult(action()), Aborted, retryPolicy);
    }

    public override IDurableFuture<T> RunAsync<T>(string name, Func<Task<T>> action)
    {
        var (completion, execution) = _stateMachine.RunFutureAsync(name, action, Aborted);
        return execution is null
            ? new DurableFuture<T>(completion, _stateMachine.JsonOptions)
            : new RunFuture<T>((RunCompletion)completion, execution, _stateMachine);
    }

    public override IDurableFuture Timer(TimeSpan duration)
    {
        var task = _stateMachine.SleepFutureAsync(duration, Aborted);
        if (task.IsCompletedSuccessfully)
            return new VoidDurableFuture(task.Result, _stateMachine);
        return new LazyTimerFuture(task, _stateMachine);
    }

    public override IDurableFuture<TResponse> CallFuture<TResponse>(string service, string handler,
        object? request = null)
    {
        return CallFutureInternal<TResponse>(service, null, handler, request, default);
    }

    public override IDurableFuture<TResponse> CallFuture<TResponse>(string service, string key, string handler,
        object? request = null)
    {
        return CallFutureInternal<TResponse>(service, key, handler, request, default);
    }

    public override IDurableFuture<TResponse> CallFuture<TResponse>(string service, string handler, object? request,
        CallOptions options)
    {
        return CallFutureInternal<TResponse>(service, null, handler, request, options);
    }

    public override IDurableFuture<TResponse> CallFuture<TResponse>(string service, string key, string handler,
        object? request, CallOptions options)
    {
        return CallFutureInternal<TResponse>(service, key, handler, request, options);
    }

    private IDurableFuture<TResponse> CallFutureInternal<TResponse>(string service, string? key, string handler,
        object? request, CallOptions options)
    {
        var (task, invocationIdIndex) =
            _stateMachine.CallFutureAsync(service, key, handler, request, options, Aborted);
        var invocationId = new InvocationIdSlot(_stateMachine, invocationIdIndex);
        if (task.IsCompletedSuccessfully)
            return new DurableFuture<TResponse>(task.Result, _stateMachine.JsonOptions, invocationId,
                invocation: _stateMachine);
        return new LazyNotificationFuture<TResponse>(task, _stateMachine.JsonOptions, invocationId,
            invocation: _stateMachine);
    }

    public override ValueTask<TResponse> Call<TResponse>(string service, string handler, object? request = null)
    {
        return _stateMachine.CallAsync<TResponse>(service, null, handler, request, default, Aborted);
    }

    public override ValueTask<TResponse> Call<TResponse>(string service, string key, string handler,
        object? request = null)
    {
        return _stateMachine.CallAsync<TResponse>(service, key, handler, request, default, Aborted);
    }

    public override ValueTask<TResponse> Call<TResponse>(string service, string handler, object? request,
        CallOptions options)
    {
        return _stateMachine.CallAsync<TResponse>(service, null, handler, request, options, Aborted);
    }

    public override ValueTask<TResponse> Call<TResponse>(string service, string key, string handler, object? request,
        CallOptions options)
    {
        return _stateMachine.CallAsync<TResponse>(service, key, handler, request, options, Aborted);
    }

    public override ValueTask<TResponse> Call<TRequest, TResponse>(string service, string handler, TRequest request,
        string? key, CallOptions options)
    {
        return _stateMachine.CallAsync<TRequest, TResponse>(service, handler, request, key, options, Aborted);
    }

    public override ValueTask CancelInvocation(string invocationId)
    {
        return _stateMachine.CancelInvocationAsync(invocationId, Aborted);
    }

    public override ValueTask<InvocationHandle> Send(string service, string handler, object? request = null,
        TimeSpan? delay = null, string? idempotencyKey = null)
    {
        return _stateMachine.SendAsync(service, null, handler, request,
            new SendOptions { Delay = delay, IdempotencyKey = idempotencyKey }, Aborted);
    }

    public override ValueTask<InvocationHandle> Send(string service, string key, string handler, object? request = null,
        TimeSpan? delay = null, string? idempotencyKey = null)
    {
        return _stateMachine.SendAsync(service, key, handler, request,
            new SendOptions { Delay = delay, IdempotencyKey = idempotencyKey }, Aborted);
    }

    public override ValueTask<InvocationHandle> Send(string service, string handler, object? request,
        SendOptions options)
    {
        return _stateMachine.SendAsync(service, null, handler, request, options, Aborted);
    }

    public override ValueTask<InvocationHandle> Send(string service, string key, string handler, object? request,
        SendOptions options)
    {
        return _stateMachine.SendAsync(service, key, handler, request, options, Aborted);
    }

    public override TClient ServiceClient<TClient>()
    {
        return ClientFactory.Create<TClient>(this);
    }

    public override TClient ObjectClient<TClient>(string key)
    {
        return ClientFactory.Create<TClient>(this, key);
    }

    public override TClient WorkflowClient<TClient>(string key)
    {
        return ClientFactory.Create<TClient>(this, key);
    }

    public override TClient ServiceSendClient<TClient>(SendOptions? options = null)
    {
        return ClientFactory.Create<TClient>(this, options: options);
    }

    public override TClient ObjectSendClient<TClient>(string key, SendOptions? options = null)
    {
        return ClientFactory.Create<TClient>(this, key, options);
    }

    public override TClient WorkflowSendClient<TClient>(string key, SendOptions? options = null)
    {
        return ClientFactory.Create<TClient>(this, key, options);
    }

    public override ValueTask<TResponse> Call<TRequest, TResponse>(string service, string handler,
        TRequest request, string? key = null)
    {
        return _stateMachine.CallAsync<TRequest, TResponse>(service, handler, request, key, default, Aborted);
    }

    public override ValueTask<InvocationHandle> Send<TRequest>(string service, string handler,
        TRequest request, string? key = null, SendOptions? options = null)
    {
        return _stateMachine.SendAsync(service, handler, request, key, options ?? default, Aborted);
    }

    public override ValueTask<T> Attach<T>(string invocationId)
    {
        return _stateMachine.AttachInvocationAsync<T>(invocationId, Aborted);
    }

    public override ValueTask<T?> GetOutput<T>(string invocationId) where T : default
    {
        return _stateMachine.GetInvocationOutputAsync<T>(invocationId, Aborted);
    }

    public override ValueTask Sleep(TimeSpan duration)
    {
        return _stateMachine.SleepAsync(duration, Aborted);
    }

    public override Awakeable<T> Awakeable<T>(ISerde<T>? serde = null)
    {
        var (id, tcs) = _stateMachine.Awakeable();
        // Flush any pending writes so the server processes prior commands before we block.
        var flushTask = _stateMachine.FlushAsync(Aborted);
        var future = AwakeableFuture(flushTask, tcs, serde);
        return new Awakeable<T>
        {
            Id = id,
            // Deferred to the first await, so an awakeable the handler only composes — or never
            // awaits at all — deserializes nothing when the runtime delivers its payload.
            Value = new DeferredFutureValue<T>(future).AsValueTask(),
            Future = future
        };
    }

    /// <summary>
    ///     Wraps an awakeable's wait as a durable future: arrival-ordered, so the awakeable ranks
    ///     among a combinator's inputs by the position its payload was delivered at, and decoded
    ///     only on the first await. Buffered commands are flushed first, as a signal does: the
    ///     server may need them before anything can resolve the awakeable, and the handler parks
    ///     on the future rather than returning here.
    /// </summary>
    private IDurableFuture<T> AwakeableFuture<T>(ValueTask flushTask,
        TaskCompletionSource<CompletionResult> tcs, ISerde<T>? serde)
    {
        // The caller's serde when it brought one, and otherwise the JSON serde, which decodes a
        // payload the runtime delivered without a value as the default rather than as a
        // malformed document — exactly what a blocking await of an awakeable has always done.
        var payloadSerde = serde ?? new JsonSerde<T>(_stateMachine.JsonOptions);
        if (flushTask.IsCompletedSuccessfully)
            return new DurableFuture<T>(tcs, _stateMachine.JsonOptions, serde: payloadSerde, invocation: _stateMachine);

        return new LazyNotificationFuture<T>(AwaitFlush(flushTask, tcs), _stateMachine.JsonOptions,
            serde: payloadSerde, wait: tcs, invocation: _stateMachine);
    }

    public override IDurableFuture<T> Signal<T>(string name)
    {
        return SignalFuture<T>(_stateMachine.RegisterSignal(name));
    }

    public override SignalHandle<T> Signal<T>()
    {
        var (index, tcs) = _stateMachine.RegisterSignal();
        return new SignalHandle<T>(index, SignalFuture<T>(tcs));
    }

    /// <summary>
    ///     Wraps a registered signal wait as a durable future. Buffered commands are flushed
    ///     first, as awakeables do: the server may need them before anything can resolve the
    ///     signal, and the handler parks on the future rather than returning here.
    /// </summary>
    private IDurableFuture<T> SignalFuture<T>(TaskCompletionSource<CompletionResult> tcs)
    {
        var flushTask = _stateMachine.FlushAsync(Aborted);
        if (flushTask.IsCompletedSuccessfully)
            return new DurableFuture<T>(tcs, _stateMachine.JsonOptions, invocation: _stateMachine);

        return new LazyNotificationFuture<T>(AwaitFlush(flushTask, tcs), _stateMachine.JsonOptions, wait: tcs,
            invocation: _stateMachine);
    }

    private static async ValueTask<TaskCompletionSource<CompletionResult>> AwaitFlush(
        ValueTask flushTask, TaskCompletionSource<CompletionResult> tcs)
    {
        await flushTask.ConfigureAwait(false);
        return tcs;
    }

    public override ValueTask ResolveSignal<T>(string invocationId, string name, T value)
    {
        ArgumentException.ThrowIfNullOrEmpty(invocationId);
        ArgumentException.ThrowIfNullOrEmpty(name);
        return _stateMachine.ResolveSignalAsync(invocationId, name, null, _stateMachine.SerializeWithSerde(value, null), Aborted);
    }

    public override ValueTask ResolveSignal<T>(string invocationId, int signalIndex, T value)
    {
        ArgumentException.ThrowIfNullOrEmpty(invocationId);
        ArgumentOutOfRangeException.ThrowIfNegative(signalIndex);
        return _stateMachine.ResolveSignalAsync(invocationId, null, (uint)signalIndex,
            _stateMachine.SerializeWithSerde(value, null), Aborted);
    }

    public override ValueTask RejectSignal(string invocationId, string name, string reason)
    {
        ArgumentException.ThrowIfNullOrEmpty(invocationId);
        ArgumentException.ThrowIfNullOrEmpty(name);
        return _stateMachine.RejectSignalAsync(invocationId, name, null, reason, SignalRejectionCode, Aborted);
    }

    public override ValueTask RejectSignal(string invocationId, int signalIndex, string reason)
    {
        ArgumentException.ThrowIfNullOrEmpty(invocationId);
        ArgumentOutOfRangeException.ThrowIfNegative(signalIndex);
        return _stateMachine.RejectSignalAsync(invocationId, null, (uint)signalIndex, reason, SignalRejectionCode,
            Aborted);
    }

    public override void ResolveAwakeable<T>(string id, T payload, ISerde<T>? serde = null)
    {
        var bytes = _stateMachine.SerializeWithSerde(payload, serde);
        _stateMachine.ResolveAwakeable(id, bytes);
    }

    public override void RejectAwakeable(string id, string reason)
    {
        _stateMachine.RejectAwakeable(id, reason);
    }
}