using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Restate.Sdk.Internal;
using Restate.Sdk.Internal.StateMachine;

namespace Restate.Sdk.Testing;

/// <summary>
///     A mock <see cref="Context" /> for unit testing stateless service handlers.
///     Side effects execute inline, calls and sends are recorded for verification.
/// </summary>
public sealed class MockContext : Context
{
    private readonly Queue<object?> _awakeableResults = new();
    private readonly Queue<object?> _unnamedSignalResults = new();
    private readonly Dictionary<string, object?> _signalResults = [];
    private readonly Dictionary<string, TerminalException> _signalFailures = [];
    private readonly List<string?> _awaitedSignals = [];
    private readonly List<RecordedSignalCompletion> _signalCompletions = [];
    private readonly Dictionary<string, TerminalException> _callFailures = [];
    private readonly Dictionary<string, object?> _callResults = [];
    private readonly List<RecordedCall> _calls = [];
    private readonly List<string> _cancellations = [];
    private readonly Dictionary<Type, object> _clients = [];
    private readonly List<RecordedSend> _sends = [];
    private readonly List<RecordedSleep> _sleeps = [];
    private int _invocationCounter;
    private ILogger _logger = NullLogger.Instance;

    // Unnamed signals allocate indices from the first user index upward, as an invocation does.
    private int _nextSignalIndex = InvocationStateMachine.FirstUserSignalIndex;

    /// <summary>Creates a new mock context with the given invocation ID.</summary>
    public MockContext(string? invocationId = null)
    {
        InvocationId = invocationId ?? $"mock-invocation-{Guid.NewGuid():N}";
        Random = new DurableRandom(12345);
        Console = new DurableConsole(() => false);
    }

    /// <inheritdoc />
    public override string InvocationId { get; }

    /// <inheritdoc />
    public override DurableRandom Random { get; }

    /// <inheritdoc />
    public override DurableConsole Console { get; }

    /// <inheritdoc />
    public override IReadOnlyDictionary<string, string> Headers { get; } = new Dictionary<string, string>();

    /// <inheritdoc />
    public override CancellationToken Aborted => CancellationToken.None;

    /// <inheritdoc />
    public override ILogger Logger => _logger;

    /// <summary>All recorded Call invocations.</summary>
    public IReadOnlyList<RecordedCall> Calls => _calls;

    /// <summary>
    ///     Signals the handler awaited, in order. Null entries are unnamed signals.
    /// </summary>
    public IReadOnlyList<string?> AwaitedSignals => _awaitedSignals;

    /// <summary>Signals the handler resolved or rejected on other invocations, in order.</summary>
    public IReadOnlyList<RecordedSignalCompletion> SignalCompletions => _signalCompletions;

    /// <summary>All recorded Send invocations.</summary>
    public IReadOnlyList<RecordedSend> Sends => _sends;

    /// <summary>All recorded Sleep invocations with their requested durations.</summary>
    public IReadOnlyList<RecordedSleep> Sleeps => _sleeps;

    /// <summary>All recorded CancelInvocation calls (invocation IDs that were cancelled).</summary>
    public IReadOnlyList<string> Cancellations => _cancellations;

    /// <summary>
    ///     Configures the return value for a Call to the given service/handler.
    /// </summary>
    public void SetupCall<T>(string service, string handler, T result)
    {
        _callResults[$"{service}/{handler}"] = result;
    }

    /// <summary>
    ///     Configures the return value for a Call to the given service/key/handler.
    /// </summary>
    public void SetupCall<T>(string service, string key, string handler, T result)
    {
        _callResults[$"{service}/{key}/{handler}"] = result;
    }

    /// <summary>
    ///     The time returned by <see cref="Now" />. Set this to control the time in tests.
    ///     Defaults to 2024-01-01T00:00:00Z.
    /// </summary>
    public DateTimeOffset CurrentTime { get; set; } = new(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>
    ///     Enqueues a value to be returned by the next <see cref="Awakeable{T}" /> call.
    ///     Values are consumed in FIFO order. If no value is enqueued, the awakeable resolves
    ///     with <c>default(T)</c>.
    /// </summary>
    public void SetupAwakeable<T>(T result)
    {
        _awakeableResults.Enqueue(result);
    }

    /// <summary>
    ///     Sets the value the named signal resolves with. Without one, the signal resolves with
    ///     <c>default(T)</c> so a handler awaiting it still completes in a unit test.
    /// </summary>
    public void SetupSignal<T>(string name, T result)
    {
        _signalResults[name] = result;
    }

    /// <summary>
    ///     Configures the named signal to be rejected with a <see cref="TerminalException" />.
    /// </summary>
    public void SetupSignalFailure(string name, TerminalException exception)
    {
        _signalFailures[name] = exception;
    }

    /// <summary>
    ///     Enqueues a value for the next unnamed signal. Values are consumed in the order the
    ///     handler awaits signals, like <see cref="SetupAwakeable{T}" />.
    /// </summary>
    public void SetupSignal<T>(T result)
    {
        _unnamedSignalResults.Enqueue(result);
    }

    /// <summary>
    ///     Configures a Call to the given service/handler to throw a <see cref="TerminalException" />.
    /// </summary>
    public void SetupCallFailure(string service, string handler, TerminalException exception)
    {
        _callFailures[$"{service}/{handler}"] = exception;
    }

    /// <summary>
    ///     Configures a Call to the given service/key/handler to throw a <see cref="TerminalException" />.
    /// </summary>
    public void SetupCallFailure(string service, string key, string handler, TerminalException exception)
    {
        _callFailures[$"{service}/{key}/{handler}"] = exception;
    }

    /// <summary>
    ///     Registers a typed client instance to be returned by <see cref="ServiceClient{TClient}" />,
    ///     <see cref="ObjectClient{TClient}" />, or <see cref="WorkflowClient{TClient}" />, and by their
    ///     send variants, instead of the generated client.
    /// </summary>
    public void RegisterClient<TClient>(TClient client) where TClient : class
    {
        _clients[typeof(TClient)] = client;
    }

    /// <summary>
    ///     Sets the logger returned by <see cref="Logger" /> (and exposed to Run blocks via
    ///     <see cref="IRunContext.Logger" />) so tests can capture handler log output.
    ///     Defaults to <see cref="NullLogger.Instance" />.
    /// </summary>
    public void SetLogger(ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
    }

    /// <inheritdoc />
    public override ValueTask<T> Run<T>(string name, Func<Task<T>> action)
    {
        return new ValueTask<T>(action());
    }

    /// <inheritdoc />
    public override ValueTask Run(string name, Func<Task> action)
    {
        return new ValueTask(action());
    }

    /// <inheritdoc />
    public override ValueTask<T> Run<T>(string name, Func<T> action)
    {
        return new ValueTask<T>(action());
    }

    /// <inheritdoc />
    public override ValueTask<T> Run<T>(string name, Func<IRunContext, Task<T>> action)
    {
        return new ValueTask<T>(action(new MockRunContext(_logger)));
    }

    /// <inheritdoc />
    public override ValueTask Run(string name, Func<IRunContext, Task> action)
    {
        return new ValueTask(action(new MockRunContext(_logger)));
    }

    /// <inheritdoc />
    public override ValueTask<T> Run<T>(string name, Func<Task<T>> action, RetryPolicy retryPolicy)
    {
        return HasEnd(retryPolicy)
            ? new ValueTask<T>(RunWithPolicy(name, action, retryPolicy))
            : new ValueTask<T>(action());
    }

    /// <inheritdoc />
    public override ValueTask Run(string name, Func<Task> action, RetryPolicy retryPolicy)
    {
        return HasEnd(retryPolicy)
            ? new ValueTask(RunWithPolicy(name, async () =>
            {
                await action().ConfigureAwait(false);
                return true;
            }, retryPolicy))
            : new ValueTask(action());
    }

    /// <inheritdoc />
    public override ValueTask<T> Run<T>(string name, Func<T> action, RetryPolicy retryPolicy)
    {
        return HasEnd(retryPolicy)
            ? new ValueTask<T>(RunWithPolicy(name, () => Task.FromResult(action()), retryPolicy))
            : new ValueTask<T>(action());
    }

    /// <summary>
    ///     Without an end, an invocation repeats the action for ever. A test would hang then, so the mock
    ///     runs such an action once and hands on what it throws.
    /// </summary>
    private static bool HasEnd(RetryPolicy policy)
    {
        return policy is { MaxAttempts: not null } or { MaxDuration: not null };
    }

    /// <summary>
    ///     Repeats the action as often as an invocation does, and ends with the same exception. It skips
    ///     the pauses, but counts them for <see cref="RetryPolicy.MaxDuration" />.
    /// </summary>
    private static async Task<T> RunWithPolicy<T>(string name, Func<Task<T>> action, RetryPolicy policy)
    {
        var watch = Stopwatch.StartNew();
        var skipped = TimeSpan.Zero;

        for (var attempt = 1; ; attempt++)
            try
            {
                return await action().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not TerminalException)
            {
                if (!policy.ShouldRetry(attempt, watch.Elapsed + skipped))
                    throw new TerminalException($"Run '{name}' failed after {attempt} attempt(s): {ex.Message}", ex, 500);

                skipped += policy.GetDelay(attempt - 1);
            }
    }

    /// <inheritdoc />
    public override ValueTask<TResponse> Call<TResponse>(string service, string handler, object? request = null)
    {
        return RecordCall<TResponse>(service, null, handler, request, default);
    }

    /// <inheritdoc />
    public override ValueTask<TResponse> Call<TResponse>(string service, string key, string handler,
        object? request = null)
    {
        return RecordCall<TResponse>(service, key, handler, request, default);
    }

    /// <inheritdoc />
    public override ValueTask<TResponse> Call<TResponse>(string service, string handler, object? request,
        CallOptions options)
    {
        return RecordCall<TResponse>(service, null, handler, request, options);
    }

    /// <inheritdoc />
    public override ValueTask<TResponse> Call<TRequest, TResponse>(string service, string handler, TRequest request,
        string? key, CallOptions options)
    {
        return RecordCall<TResponse>(service, key, handler, request, options);
    }

    /// <inheritdoc />
    public override ValueTask<TResponse> Call<TResponse>(string service, string key, string handler, object? request,
        CallOptions options)
    {
        return RecordCall<TResponse>(service, key, handler, request, options);
    }

    /// <inheritdoc />
    public override ValueTask CancelInvocation(string invocationId)
    {
        _cancellations.Add(invocationId);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public override ValueTask<InvocationHandle> Send(string service, string handler, object? request = null,
        TimeSpan? delay = null, string? idempotencyKey = null)
    {
        return RecordSend(service, null, handler, request,
            new SendOptions { Delay = delay, IdempotencyKey = idempotencyKey });
    }

    /// <inheritdoc />
    public override ValueTask<InvocationHandle> Send(string service, string key, string handler, object? request = null,
        TimeSpan? delay = null, string? idempotencyKey = null)
    {
        return RecordSend(service, key, handler, request,
            new SendOptions { Delay = delay, IdempotencyKey = idempotencyKey });
    }

    /// <inheritdoc />
    public override ValueTask<InvocationHandle> Send(string service, string handler, object? request,
        SendOptions options)
    {
        return RecordSend(service, null, handler, request, options);
    }

    /// <inheritdoc />
    public override ValueTask<InvocationHandle> Send(string service, string key, string handler, object? request,
        SendOptions options)
    {
        return RecordSend(service, key, handler, request, options);
    }

    /// <summary>
    ///     Records a call the way the handler paths journal one: the flow-control options and the
    ///     request are validated first, so a limit key without a scope fails in a unit test exactly as
    ///     it does against a server, and only then is the call recorded and the configured result or
    ///     failure returned.
    /// </summary>
    private ValueTask<TResponse> RecordCall<TResponse>(string service, string? key, string handler, object? request,
        CallOptions options, string method = "Call<T>")
    {
        FlowControl.Validate(options.Scope, options.LimitKey, nameof(options));
        MisplacedArgument.ValidateHandlerRequest(request, method, key);
        _calls.Add(new RecordedCall(service, key, handler, request, options.IdempotencyKey)
        {
            Scope = options.Scope,
            LimitKey = options.LimitKey
        });
        var lookupKey = key is not null ? $"{service}/{key}/{handler}" : $"{service}/{handler}";
        if (_callFailures.TryGetValue(lookupKey, out var failure))
            return new ValueTask<TResponse>(Task.FromException<TResponse>(failure).Observed());
        if (_callResults.TryGetValue(lookupKey, out var result))
            return new ValueTask<TResponse>(
                MockValue.Read<TResponse>(result, $"The result of '{lookupKey}' was prepared"));
        return new ValueTask<TResponse>(default(TResponse)!);
    }

    /// <summary>
    ///     Records a call and hands its result or failure back as an already-completed future carrying a
    ///     deterministic invocation id, minted from the same counter as the mock's sends, so a
    ///     handler that reads <see cref="IDurableFuture{T}.InvocationId" /> sees a non-null id
    ///     under test as it does in production.
    /// </summary>
    private IDurableFuture<TResponse> RecordCallFuture<TResponse>(string service, string? key, string handler,
        object? request, CallOptions options)
    {
        var call = RecordCall<TResponse>(service, key, handler, request, options, "CallFuture<T>");
        var invocationId = $"mock-inv-{Interlocked.Increment(ref _invocationCounter)}";
        return call.IsCompletedSuccessfully
            ? new CompletedFuture<TResponse>(call.Result, invocationId)
            : new EagerFuture<TResponse>(call.AsTask(), invocationId);
    }

    /// <summary>Records a send, validating the flow-control options and the request as the handler paths do.</summary>
    private ValueTask<InvocationHandle> RecordSend(string service, string? key, string handler, object? request,
        SendOptions options)
    {
        FlowControl.Validate(options.Scope, options.LimitKey, nameof(options));
        MisplacedArgument.ValidateHandlerRequest(request, "Send", key);
        DelayEnd.ValidateHandlerDelay(options.Delay);
        _sends.Add(new RecordedSend(service, key, handler, request, options.Delay, options.IdempotencyKey)
        {
            Scope = options.Scope,
            LimitKey = options.LimitKey
        });
        return new ValueTask<InvocationHandle>(
            new InvocationHandle($"mock-inv-{Interlocked.Increment(ref _invocationCounter)}"));
    }

    /// <inheritdoc />
    public override TClient ServiceClient<TClient>()
    {
        return Client<TClient>();
    }

    /// <inheritdoc />
    public override TClient ObjectClient<TClient>(string key)
    {
        return Client<TClient>(key);
    }

    /// <inheritdoc />
    public override TClient WorkflowClient<TClient>(string key)
    {
        return Client<TClient>(key);
    }

    /// <inheritdoc />
    public override TClient ServiceSendClient<TClient>(SendOptions? options = null)
    {
        return Client<TClient>(options: options);
    }

    /// <inheritdoc />
    public override TClient ObjectSendClient<TClient>(string key, SendOptions? options = null)
    {
        return Client<TClient>(key, options);
    }

    /// <inheritdoc />
    public override TClient WorkflowSendClient<TClient>(string key, SendOptions? options = null)
    {
        return Client<TClient>(key, options);
    }

    /// <summary>The client that the test registered, or the generated one, which calls and sends through this mock.</summary>
    private TClient Client<TClient>(string? key = null, SendOptions? options = null) where TClient : class
    {
        if (_clients.TryGetValue(typeof(TClient), out var registered))
            return (TClient)registered;

        try
        {
            return ClientFactory.Create<TClient>(this, key, options);
        }
        catch (NotSupportedException ex)
        {
            throw new NotSupportedException(
                $"There is no generated client '{typeof(TClient).Name}'. Give the mock your own one with " +
                $"{nameof(RegisterClient)}, or use Call and Send with the names of the service and the handler.", ex);
        }
    }

    /// <inheritdoc />
    public override ValueTask Sleep(TimeSpan duration)
    {
        DelayEnd.ValidateHandlerDelay(duration);
        _sleeps.Add(new RecordedSleep(duration));
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public override Awakeable<T> Awakeable<T>(ISerde<T>? serde = null)
    {
        var id = $"mock-awakeable-{Interlocked.Increment(ref _invocationCounter)}";
        var value = _awakeableResults.Count > 0
            ? MockValue.Read<T>(_awakeableResults.Dequeue(), "The awakeable was prepared")
            : default!;
        return new Awakeable<T>
        {
            Id = id,
            Value = new ValueTask<T>(value),
            Future = new CompletedFuture<T>(value)
        };
    }

    /// <inheritdoc />
    public override IDurableFuture<T> Signal<T>(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        _awaitedSignals.Add(name);

        if (_signalFailures.TryGetValue(name, out var failure))
            return new EagerFuture<T>(Task.FromException<T>(failure));

        return new CompletedFuture<T>(_signalResults.TryGetValue(name, out var result)
            ? MockValue.Read<T>(result, $"The signal '{name}' was prepared")
            : default!);
    }

    /// <inheritdoc />
    public override SignalHandle<T> Signal<T>()
    {
        _awaitedSignals.Add(null);

        // Indices start at the first user index and advance by one, so a test can assert the
        // index the handler published and resolve the signal with it.
        var future = new CompletedFuture<T>(_unnamedSignalResults.Count > 0
            ? MockValue.Read<T>(_unnamedSignalResults.Dequeue(), "The unnamed signal was prepared")
            : default!);
        return new SignalHandle<T>(_nextSignalIndex++, future);
    }

    /// <inheritdoc />
    public override ValueTask ResolveSignal<T>(string invocationId, string name, T value)
    {
        ArgumentException.ThrowIfNullOrEmpty(invocationId);
        ArgumentException.ThrowIfNullOrEmpty(name);
        _signalCompletions.Add(new RecordedSignalCompletion(invocationId, name, null, value, null));
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public override ValueTask ResolveSignal<T>(string invocationId, int signalIndex, T value)
    {
        ArgumentException.ThrowIfNullOrEmpty(invocationId);
        _signalCompletions.Add(new RecordedSignalCompletion(invocationId, null, signalIndex, value, null));
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public override ValueTask RejectSignal(string invocationId, string name, string reason)
    {
        ArgumentException.ThrowIfNullOrEmpty(invocationId);
        ArgumentException.ThrowIfNullOrEmpty(name);
        _signalCompletions.Add(new RecordedSignalCompletion(invocationId, name, null, null, reason));
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public override ValueTask RejectSignal(string invocationId, int signalIndex, string reason)
    {
        ArgumentException.ThrowIfNullOrEmpty(invocationId);
        _signalCompletions.Add(new RecordedSignalCompletion(invocationId, null, signalIndex, null, reason));
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public override void ResolveAwakeable<T>(string id, T payload, ISerde<T>? serde = null)
    {
    }

    /// <inheritdoc />
    public override void RejectAwakeable(string id, string reason)
    {
    }

    /// <inheritdoc />
    public override ValueTask<DateTimeOffset> Now()
    {
        return new ValueTask<DateTimeOffset>(CurrentTime);
    }

    /// <inheritdoc />
    public override ValueTask<T> Attach<T>(string invocationId)
    {
        return new ValueTask<T>(default(T)!);
    }

    /// <inheritdoc />
    public override ValueTask<T?> GetOutput<T>(string invocationId) where T : default
    {
        return new ValueTask<T?>(default(T));
    }

    /// <inheritdoc />
    public override ValueTask<TResponse> Call<TRequest, TResponse>(string service, string handler, TRequest request,
        string? key = null)
    {
        return RecordCall<TResponse>(service, key, handler, request, default);
    }

    /// <inheritdoc />
    public override ValueTask<InvocationHandle> Send<TRequest>(string service, string handler, TRequest request,
        string? key = null, SendOptions? options = null)
    {
        return RecordSend(service, key, handler, request, options ?? default);
    }

    /// <inheritdoc />
    public override IDurableFuture<T> RunAsync<T>(string name, Func<Task<T>> action)
    {
        Task<T> execution;
        try
        {
            execution = action();
        }
        catch (Exception ex)
        {
            // An action that is not async throws here. The handler sees it when it awaits the future.
            execution = Task.FromException<T>(ex);
        }

        return new EagerFuture<T>(execution);
    }

    /// <inheritdoc />
    public override IDurableFuture Timer(TimeSpan duration)
    {
        DelayEnd.ValidateHandlerDelay(duration);
        return new CompletedVoidFuture();
    }

    /// <inheritdoc />
    public override IDurableFuture<TResponse> CallFuture<TResponse>(string service, string handler,
        object? request = null)
    {
        return RecordCallFuture<TResponse>(service, null, handler, request, default);
    }

    /// <inheritdoc />
    public override IDurableFuture<TResponse> CallFuture<TResponse>(string service, string key, string handler,
        object? request = null)
    {
        return RecordCallFuture<TResponse>(service, key, handler, request, default);
    }

    /// <inheritdoc />
    public override IDurableFuture<TResponse> CallFuture<TResponse>(string service, string handler, object? request,
        CallOptions options)
    {
        return RecordCallFuture<TResponse>(service, null, handler, request, options);
    }

    /// <inheritdoc />
    public override IDurableFuture<TResponse> CallFuture<TResponse>(string service, string key, string handler,
        object? request, CallOptions options)
    {
        return RecordCallFuture<TResponse>(service, key, handler, request, options);
    }

    /// <inheritdoc />
    public override ValueTask<T[]> All<T>(params ReadOnlySpan<IDurableFuture<T>> futures)
    {
        var futuresCopy = new IDurableFuture<T>[futures.Length];
        futures.CopyTo(futuresCopy);
        return AwaitAll(futuresCopy);

        static async ValueTask<T[]> AwaitAll(IDurableFuture<T>[] items)
        {
            var results = new T[items.Length];
            for (var i = 0; i < items.Length; i++)
                results[i] = await items[i].GetResult();
            return results;
        }
    }

    /// <inheritdoc />
    public override ValueTask<T> Race<T>(params ReadOnlySpan<IDurableFuture<T>> futures)
    {
        return futures.Length > 0 ? futures[0].GetResult() : throw new ArgumentException("No futures provided");
    }

    /// <inheritdoc />
    public override ValueTask<T> Any<T>(params ReadOnlySpan<IDurableFuture<T>> futures)
    {
        var futuresCopy = new IDurableFuture<T>[futures.Length];
        futures.CopyTo(futuresCopy);
        return AwaitAny(futuresCopy);

        static async ValueTask<T> AwaitAny(IDurableFuture<T>[] items)
        {
            List<Exception>? errors = null;
            foreach (var item in items)
                try
                {
                    return await item.GetResult();
                }
                catch (Exception ex) when (IsBranchFailure(item, ex))
                {
                    errors ??= new List<Exception>(items.Length);
                    errors.Add(ex);
                }

            throw new AggregateException("All durable futures failed.", errors ?? []);
        }
    }

    /// <inheritdoc />
    public override ValueTask<SettledResult<T>[]> AllSettled<T>(params ReadOnlySpan<IDurableFuture<T>> futures)
    {
        var futuresCopy = new IDurableFuture<T>[futures.Length];
        futures.CopyTo(futuresCopy);
        return AwaitAllSettled(futuresCopy);

        static async ValueTask<SettledResult<T>[]> AwaitAllSettled(IDurableFuture<T>[] items)
        {
            var results = new SettledResult<T>[items.Length];
            for (var i = 0; i < items.Length; i++)
                try
                {
                    results[i] = SettledResult<T>.Success(await items[i].GetResult());
                }
                catch (Exception ex) when (IsBranchFailure(items[i], ex))
                {
                    results[i] = SettledResult<T>.Failure(ex);
                }

            return results;
        }
    }

    /// <inheritdoc />
    public override async IAsyncEnumerable<(IDurableFuture future, Exception? error)> WaitAll(
        params IDurableFuture[] futures)
    {
        foreach (var future in futures)
        {
            Exception? error = null;
            try
            {
                await future.GetResult();
            }
            catch (Exception ex) when (IsBranchFailure(future, ex))
            {
                error = ex;
            }

            yield return (future, error);
        }
    }

    /// <summary>
    ///     Whether a combinator reports the failure of this future. An exception of a RunAsync action
    ///     that is not terminal is thrown instead: in a real invocation it ends the attempt.
    /// </summary>
    private static bool IsBranchFailure(IDurableFuture future, Exception exception)
    {
        return exception is TerminalException || future is not IMockRunFuture;
    }

    private sealed class CompletedFuture<T> : IDurableFuture<T>
    {
        private readonly T _value;

        public CompletedFuture(T value, string? invocationId = null)
        {
            _value = value;
            InvocationId = invocationId;
        }

        public ValueTask<T> GetResult()
        {
            return new ValueTask<T>(_value);
        }

        ValueTask<object?> IDurableFuture.GetResult()
        {
            return new ValueTask<object?>(_value);
        }

        /// <summary>
        ///     The deterministic id the mock minted for a call future, or null for a signal
        ///     future, which starts no invocation — the same split the real context makes.
        /// </summary>
        public string? InvocationId { get; }
    }

    private sealed class EagerFuture<T> : IDurableFuture<T>, IMockRunFuture
    {
        private readonly Task<T> _task;

        public EagerFuture(Task<T> task, string? invocationId = null)
        {
            _task = task.Observed();
            InvocationId = invocationId;
        }

        public ValueTask<T> GetResult()
        {
            return new ValueTask<T>(_task);
        }

        ValueTask<object?> IDurableFuture.GetResult()
        {
            return HandlerWait.Untyped(GetResult());
        }

        public string? InvocationId { get; }
    }

    private sealed class CompletedVoidFuture : IDurableFuture
    {
        public ValueTask<object?> GetResult()
        {
            return new ValueTask<object?>((object?)null);
        }
    }

    private sealed class MockRunContext(ILogger logger) : IRunContext
    {
        public CancellationToken CancellationToken => CancellationToken.None;
        public ILogger Logger { get; } = logger;
    }
}

/// <summary>A recorded Call invocation.</summary>
public sealed record RecordedCall(
    string Service,
    string? Key,
    string Handler,
    object? Request,
    string? IdempotencyKey = null)
{
    /// <summary>Flow-control scope the call was made in, when the caller set one.</summary>
    public string? Scope { get; init; }

    /// <summary>Flow-control limit key the call was made with, when the caller set one.</summary>
    public string? LimitKey { get; init; }
}

/// <summary>A recorded Send invocation.</summary>
public sealed record RecordedSend(
    string Service,
    string? Key,
    string Handler,
    object? Request,
    TimeSpan? Delay,
    string? IdempotencyKey)
{
    /// <summary>Flow-control scope the send was made in, when the caller set one.</summary>
    public string? Scope { get; init; }

    /// <summary>Flow-control limit key the send was made with, when the caller set one.</summary>
    public string? LimitKey { get; init; }
}

/// <summary>
///     A recorded signal resolution or rejection on another invocation. Exactly one of
///     <paramref name="Name" /> and <paramref name="SignalIndex" /> is set, and exactly one of
///     <paramref name="Value" /> and <paramref name="RejectionReason" />.
/// </summary>
public sealed record RecordedSignalCompletion(
    string InvocationId,
    string? Name,
    int? SignalIndex,
    object? Value,
    string? RejectionReason);

/// <summary>A recorded Sleep invocation.</summary>
public sealed record RecordedSleep(TimeSpan Duration);