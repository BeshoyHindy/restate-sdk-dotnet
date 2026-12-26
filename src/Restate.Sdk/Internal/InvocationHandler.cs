using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipelines;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Restate.Sdk.Endpoint;
using Restate.Sdk.Internal.Context;
using Restate.Sdk.Internal.Protocol;
using Restate.Sdk.Internal.Serde;
using Restate.Sdk.Internal.StateMachine;
using Gen = Restate.Sdk.Internal.Protocol.Generated;

namespace Restate.Sdk.Internal;

internal sealed class InvocationHandler
{
    internal static readonly ActivitySource ActivitySource = new(RestateMetrics.MeterName);
    private readonly ILoggerFactory _loggerFactory;
    private readonly CancellationToken _hostStopping;
    private readonly RestateTelemetryOptions _telemetryOptions;

    // Loggers resolved once and cached: the category set is fixed at startup, and MEL's
    // LoggerFactory.CreateLogger takes a global lock per call — resolving per invocation
    // would serialize every in-flight invocation on that lock twice per request.
    private readonly ILogger _invocationLogger;
    private readonly ConcurrentDictionary<string, ILogger>? _serviceLoggers;

    public InvocationHandler(ILoggerFactory? loggerFactory = null, RestateTelemetryOptions? telemetryOptions = null)
    {
        _loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
        _telemetryOptions = telemetryOptions ?? new RestateTelemetryOptions();
        _invocationLogger = _loggerFactory.CreateLogger("Restate.Invocation");
        _serviceLoggers = ReferenceEquals(_loggerFactory, NullLoggerFactory.Instance)
            ? null
            : new ConcurrentDictionary<string, ILogger>(StringComparer.Ordinal);
    }

    // An overload, because the compiled Lambda and Testing packages call the constructor above. A container
    // takes this one when it has a host lifetime.
    public InvocationHandler(IHostApplicationLifetime lifetime, ILoggerFactory? loggerFactory = null,
        RestateTelemetryOptions? telemetryOptions = null) : this(loggerFactory, telemetryOptions)
    {
        _hostStopping = lifetime.ApplicationStopping;
    }

    /// <summary>
    ///     Whether the token of an attempt is cancelled because an AWS Lambda function runs out of time, which
    ///     still answers. On other hosts it means that the connection is lost.
    /// </summary>
    internal bool OnLambda { get; init; }

    // The signature that the compiled Restate.Sdk.Lambda 0.5.0 calls. NuGet lets a project combine it
    // with a newer Restate.Sdk.
    public Task HandleAsync(
        PipeReader requestBodyReader,
        PipeWriter responseBodyWriter,
        ServiceDefinition service,
        HandlerDefinition handler,
        IServiceProvider serviceProvider,
        ServiceProtocolVersion protocolVersion,
        CancellationToken ct)
    {
        return HandleAsync(requestBodyReader, responseBodyWriter, service, handler, serviceProvider,
            protocolVersion, ct, traceParent: null, traceState: null);
    }

    public async Task HandleAsync(
        PipeReader requestBodyReader,
        PipeWriter responseBodyWriter,
        ServiceDefinition service,
        HandlerDefinition handler,
        IServiceProvider serviceProvider,
        ServiceProtocolVersion protocolVersion,
        CancellationToken ct,
        string? traceParent = null,
        string? traceState = null)
    {
        var startTimestamp = Stopwatch.GetTimestamp();
        var outcome = InvocationOutcome.Error;
        var logger = _invocationLogger;
        var jsonOptions = JsonSerde.SerializerOptions;
        // Not disposed: the request body belongs to the caller, which may still have to read it to its end.
        var reader = new ProtocolReader(requestBodyReader);
        using var writer = new ProtocolWriter(responseBodyWriter);

        using var sm = new InvocationStateMachine(reader, writer, jsonOptions, logger, protocolVersion,
            _telemetryOptions.EnableOperationActivities)
        {
            ServiceName = service.Name,
            HandlerName = handler.Name
        };
        using var incomingCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // Runs at once when the host is stopping already.
        using var stopping = _hostStopping.UnsafeRegister(
            static state => ((InvocationStateMachine)state!).StopWaiting(), sm);
        using var aborted = ct.UnsafeRegister(
            static state => ((InvocationStateMachine)state!).GiveUpRuns(), sm);
        Task? incomingTask = null;
        Activity? activity = null;
        IDisposable? invocationLogScope = null;

        try
        {
            var startInfo = await sm.StartAsync(ct).ConfigureAwait(false);

            Log.InvocationStarted(logger, service.Name, handler.Name, startInfo.InvocationId);

            activity = StartActivity(service, handler, sm.Headers, startInfo.InvocationId, traceParent, traceState);

            // ctx.Logger: replay-aware wrapper over a handler-facing logger, with an
            // invocation-id scope spanning the handler execution. Skipped entirely when
            // no logger factory is configured (e.g. Lambda without UseLoggerFactory).
            ILogger contextLogger = NullLogger.Instance;
            if (_serviceLoggers is not null)
            {
                var handlerLogger = _serviceLoggers.GetOrAdd(
                    service.Name, static (name, factory) => factory.CreateLogger(name), _loggerFactory);
                contextLogger = new ReplayAwareLogger(handlerLogger, sm);
                invocationLogScope = handlerLogger.BeginScope(
                    new InvocationLogScope(startInfo.InvocationId, service.Name, handler.Name));
            }

            incomingTask = sm.ProcessIncomingMessagesAsync(incomingCts.Token);

            // Use the linked token so the handler cancels when either:
            // (a) the external caller cancels, or (b) the incoming reader detects connection close.
            var handlerToken = incomingCts.Token;
            var context = CreateContext(sm, service.Type, handler.IsShared, contextLogger, handlerToken);

            var input = InputReader.Read(
                handler, startInfo.Input, readBefore: sm.IsReplaying, logger, service.Name,
                startInfo.InvocationId);

            var serviceInstance = service.Factory(serviceProvider);
            var result = await handler.Invoker(serviceInstance, context, input, handlerToken).ConfigureAwait(false);

            // Handler code may have swallowed the exception that decided the outcome of the attempt.
            if (sm.JournalMismatch is not null)
            {
                await ReportJournalMismatchAsync(sm, logger, activity).ConfigureAwait(false);
            }
            else if (sm.ToldToSuspend)
            {
                outcome = await SuspendAsync(sm, logger, activity, startTimestamp, ct).ConfigureAwait(false);
            }
            else
            {
                var output = result is not null
                    ? sm.SerializeResult(result, handler.OutputType)
                    : ReadOnlyMemory<byte>.Empty;
                await sm.CompleteAsync(output, ct).ConfigureAwait(false);
                outcome = InvocationOutcome.Success;

                Log.InvocationCompleted(logger, sm.InvocationId);
            }
        }
        catch (Exception) when (sm.JournalMismatch is not null)
        {
            // First, because cleanup code may have thrown something else since. Retryable, not
            // terminal: redeploying the code the journal was written by must recover the
            // invocation, which an OutputCommand failure would forbid.
            await ReportJournalMismatchAsync(sm, logger, activity).ConfigureAwait(false);
        }
        catch (Exception ex) when (sm.ToldToSuspend || ex is SuspensionException)
        {
            // A wait that cannot end in this attempt threw, whatever became of its exception since.
            outcome = await SuspendAsync(sm, logger, activity, startTimestamp, ct).ConfigureAwait(false);
        }
        catch (TerminalException ex)
        {
            outcome = InvocationOutcome.TerminalError;
            if (!LogLostConnection(sm, logger, ex, startTimestamp, ct))
                Log.TerminalException(
                    logger, ex, service.Name, handler.Name, sm.InvocationId, ex.Code, ex.Message);
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            try { await sm.FailTerminalAsync(ex.Code, ex.Message, CancellationToken.None).ConfigureAwait(false); }
            catch { /* Stream already broken — nothing more we can do */ }
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            outcome = InvocationOutcome.Cancelled;
            if (!LogLostConnection(sm, logger, ex, startTimestamp, ct))
                LogFunctionTimeout(sm, logger, startTimestamp);
            // Best effort: end the body with a retryable ErrorMessage so the response stays
            // protocol-well-formed. On Lambda the body is returned as HTTP 200 — without a
            // terminal frame the runtime would classify it as a protocol error instead of a
            // clean retry, defeating the graceful-abort margin.
            try { await sm.FailAsync(500, "The invocation attempt was cancelled", CancellationToken.None).ConfigureAwait(false); }
            catch { /* Stream already broken — nothing more we can do */ }
        }
        catch (ProtocolException ex)
        {
            if (!LogLostConnection(sm, logger, ex, startTimestamp, ct))
                Log.ProtocolError(logger, ex, service.Name, handler.Name, sm.InvocationId);
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            try { await sm.FailAsync(500, ex.Message, CancellationToken.None).ConfigureAwait(false); }
            catch { /* Stream already broken */ }
        }
        catch (Exception ex)
        {
            if (!LogLostConnection(sm, logger, ex, startTimestamp, ct))
                Log.InvocationFailed(logger, ex, service.Name, handler.Name, sm.InvocationId);
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            try { await sm.FailAsync(500, ex.Message, CancellationToken.None).ConfigureAwait(false); }
            catch { /* Stream already broken */ }
        }
        finally
        {
            invocationLogScope?.Dispose();

            if (activity is not null)
            {
                activity.SetTag("restate.journal.commands", sm.JournalCommandCount);
                activity.SetTag("restate.replayed", sm.ReplayedCommandCount > 1);
                activity.Dispose();
            }

            RestateMetrics.RecordInvocation(
                service.Name, handler.Name, outcome,
                Stopwatch.GetElapsedTime(startTimestamp), sm.ReplayedCommandCount);

            // A run may outlive the attempt. What it writes now would end up in another response.
            sm.Shut();

            // Each cleanup operation is wrapped in try-catch because the stream may already
            // be in a broken state. Without this, a failure in any cleanup step would prevent
            // the remaining cleanup from executing AND propagate an exception to Kestrel.
            try { writer.Complete(); } catch { /* already completed or broken */ }

            // Cancel and await the incoming reader task: a pipe allows one read at a time, and the
            // caller reads or completes the request body after this method returns.
            try { await incomingCts.CancelAsync().ConfigureAwait(false); } catch { /* ignore */ }
            if (incomingTask is not null)
                try
                {
                    await incomingTask.ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or IOException)
                {
                    // Stopped above, or the connection is closed. If that cost the attempt its result, it is logged.
                    Log.IncomingReaderStopped(logger, ex, sm.InvocationId);
                }
                catch (Exception ex)
                {
                    // The reader faulted (e.g. a trailing malformed frame) after the invocation
                    // outcome was already decided and written. Log it — rethrowing here would
                    // discard the completed response (on Lambda: turn success into a retry).
                    Log.IncomingReaderFailed(logger, ex, service.Name, handler.Name, sm.InvocationId);
                }
        }
    }

    /// <summary>
    ///     Reports a journal mismatch to the runtime as an ErrorMessage with the
    ///     <c>JOURNAL_MISMATCH</c> code and RETRY behavior, naming the journal index it was
    ///     detected at. No OutputCommand is written: the invocation keeps its journal and a
    ///     deployment of the handler code that wrote it can still complete it.
    /// </summary>
    private static async Task ReportJournalMismatchAsync(
        InvocationStateMachine sm, ILogger logger, Activity? activity)
    {
        var mismatch = sm.JournalMismatch!;
        Log.JournalMismatch(logger, sm.ServiceName, sm.HandlerName, sm.InvocationId, mismatch.JournalIndex,
            mismatch.Message);
        activity?.SetStatus(ActivityStatusCode.Error, mismatch.Message);

        try
        {
            await sm.FailAsync(
                JournalMismatchException.ErrorCode, mismatch.Message, Gen.ErrorBehavior.Retry,
                (uint)mismatch.JournalIndex, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            /* Stream already broken — nothing more we can do */
        }
    }

    private async Task<InvocationOutcome> SuspendAsync(InvocationStateMachine sm, ILogger logger,
        Activity? activity, long startTimestamp, CancellationToken ct)
    {
        await sm.UntilRunsEndAsync().ConfigureAwait(false);
        // Before the last frame, because Restate may close the connection once it has that.
        var isLost = IsConnectionLost(sm, ct);
        var isTimedOut = OnLambda && ct.IsCancellationRequested;

        Exception? failure = null;
        try { failure = await sm.SuspendAsync(CancellationToken.None).ConfigureAwait(false); }
        catch { /* Stream already broken — nothing more we can do */ }

        if (failure is not null)
            activity?.SetStatus(ActivityStatusCode.Error, failure.Message);

        if (isTimedOut)
            LogFunctionTimeout(sm, logger, startTimestamp);

        if (isLost)
            LogLostConnection(sm, logger, failure, startTimestamp);
        else if (failure is null)
            Log.InvocationSuspending(logger, sm.InvocationId);
        else
            Log.InvocationFailed(logger, failure, sm.ServiceName, sm.HandlerName, sm.InvocationId);

        return failure is null ? InvocationOutcome.Suspended : InvocationOutcome.Error;
    }

    private bool IsConnectionLost(InvocationStateMachine sm, CancellationToken ct)
    {
        return !OnLambda && (ct.IsCancellationRequested || sm.ConnectionLost);
    }

    /// <summary>
    ///     Logs that the connection is lost, if it is. Restate then gets no outcome from this attempt, so the
    ///     caller logs none. What the handler threw goes with it, unless it only says that the attempt was stopped.
    /// </summary>
    private bool LogLostConnection(InvocationStateMachine sm, ILogger logger, Exception? error, long startTimestamp,
        CancellationToken ct)
    {
        if (!IsConnectionLost(sm, ct))
            return false;

        LogLostConnection(sm, logger, error is OperationCanceledException ? null : error, startTimestamp);
        return true;
    }

    private static void LogLostConnection(InvocationStateMachine sm, ILogger logger, Exception? error,
        long startTimestamp)
    {
        var elapsed = Stopwatch.GetElapsedTime(startTimestamp);
        Log.ConnectionLost(logger, error, elapsed, sm.ServiceName, sm.HandlerName, sm.InvocationId);
    }

    private static void LogFunctionTimeout(InvocationStateMachine sm, ILogger logger, long startTimestamp)
    {
        var elapsed = Stopwatch.GetElapsedTime(startTimestamp);
        Log.FunctionTimedOut(logger, elapsed, sm.ServiceName, sm.HandlerName, sm.InvocationId);
    }

    private static Activity? StartActivity(
        ServiceDefinition service, HandlerDefinition handler,
        IReadOnlyDictionary<string, string> headers, string invocationId, string? traceParent, string? traceState)
    {
        // No listeners (the production default without tracing) — skip the header lookup
        // and name formatting entirely instead of allocating per invocation.
        if (!ActivitySource.HasListeners())
            return null;

        var parent = FindParentContext(headers, traceParent, traceState);
        var current = Activity.Current;
        // Without another parent the span would go under the current activity. ASP.NET Core makes one for its
        // own log lines, which is not sampled, and then the default sampler of OpenTelemetry drops the span.
        // An activity without a source that somebody records stays the parent.
        var startsTrace = parent == default && current is { Source.Name.Length: 0, Recorded: false };
        if (startsTrace)
            Activity.Current = null;

        var activity = ActivitySource.StartActivity(
            handler.GetActivityDisplayName(service.Name), ActivityKind.Server, parent);

        if (activity is null && startsTrace)
            Activity.Current = current;

        if (activity is not null)
        {
            activity.SetTag("restate.invocation.id", invocationId);
            activity.SetTag("restate.service", service.Name);
            activity.SetTag("restate.handler", handler.Name);
            activity.SetTag("rpc.service", service.Name);
            activity.SetTag("rpc.method", handler.Name);
            activity.SetTag("rpc.system", "restate");
        }

        return activity;
    }

    /// <summary>
    ///     The parent of the invocation's span: the attempt, whose context the server sends with the
    ///     request when it traces, and otherwise the original caller, whose headers are stored with the
    ///     input. The default value when neither sent one.
    /// </summary>
    private static ActivityContext FindParentContext(
        IReadOnlyDictionary<string, string> headers, string? traceParent, string? traceState)
    {
        if (ActivityContext.TryParse(traceParent, traceState, out var attempt))
            // The span of the web framework sits between the two, but only when a listener asked for
            // it, which gives it a named source. Others appear in no trace.
            return Activity.Current is { Source.Name.Length: > 0 } request && request.TraceId == attempt.TraceId
                ? request.Context
                : attempt;

        headers.TryGetValue("traceparent", out var callerParent);
        headers.TryGetValue("tracestate", out var callerState);
        ActivityContext.TryParse(callerParent, callerState, out var caller);
        return caller;
    }

    private static Restate.Sdk.Context CreateContext(
        InvocationStateMachine sm, ServiceType serviceType, bool isShared, ILogger contextLogger,
        CancellationToken ct)
    {
        return serviceType switch
        {
            ServiceType.Service => new DefaultContext(sm, contextLogger, ct),
            ServiceType.VirtualObject => isShared
                ? new DefaultSharedObjectContext(sm, contextLogger, ct)
                : new DefaultObjectContext(sm, contextLogger, ct),
            ServiceType.Workflow => isShared
                ? new DefaultSharedWorkflowContext(sm, contextLogger, ct)
                : new DefaultWorkflowContext(sm, contextLogger, ct),
            _ => new DefaultContext(sm, contextLogger, ct)
        };
    }
}