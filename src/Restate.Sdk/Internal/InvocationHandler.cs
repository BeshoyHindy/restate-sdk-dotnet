using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipelines;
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
            _telemetryOptions.EnableOperationActivities);
        using var incomingCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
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
                invocationLogScope = handlerLogger.BeginScope(new InvocationLogScope(startInfo.InvocationId));
            }

            incomingTask = sm.ProcessIncomingMessagesAsync(incomingCts.Token);

            // Use the linked token so the handler cancels when either:
            // (a) the external caller cancels, or (b) the incoming reader detects connection close.
            var handlerToken = incomingCts.Token;
            var context = CreateContext(sm, service.Type, handler.IsShared, contextLogger, handlerToken);

            object? input = null;
            if (handler.InputDeserializer is not null)
                input = handler.InputDeserializer(new ReadOnlySequence<byte>(startInfo.Input));

            var serviceInstance = service.Factory(serviceProvider);
            var result = await handler.Invoker(serviceInstance, context, input, handlerToken).ConfigureAwait(false);

            // Defensive: never write Output/End after a SuspensionMessage or a journal mismatch.
            // Catching Exception around durable awaits in user code is unsupported (same caveat
            // as other SDKs) — if the SuspensionException or the JournalMismatchException was
            // swallowed there, the recorded invocation state still wins.
            if (sm.JournalMismatch is { } swallowedMismatch)
            {
                outcome = InvocationOutcome.Error;
                await ReportJournalMismatchAsync(sm, swallowedMismatch, logger, activity).ConfigureAwait(false);
            }
            else if (sm.State != InvocationState.Suspended)
            {
                var output = result is not null
                    ? sm.SerializeObject(result)
                    : ReadOnlyMemory<byte>.Empty;
                await sm.CompleteAsync(output, ct).ConfigureAwait(false);
                outcome = InvocationOutcome.Success;

                Log.InvocationCompleted(logger, sm.InvocationId);
            }
            else
            {
                outcome = InvocationOutcome.Suspended;
            }
        }
        catch (TerminalException) when (sm.JournalMismatch is { } swallowedMismatch)
        {
            // The handler swallowed the mismatch and failed terminally in its place. The recorded
            // mismatch still wins: an OutputCommand failure would end the invocation for good.
            outcome = InvocationOutcome.Error;
            await ReportJournalMismatchAsync(sm, swallowedMismatch, logger, activity).ConfigureAwait(false);
        }
        catch (TerminalException ex)
        {
            outcome = InvocationOutcome.TerminalError;
            Log.TerminalException(logger, sm.InvocationId, ex.Code);
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            try { await sm.FailTerminalAsync(ex.Code, ex.Message, CancellationToken.None).ConfigureAwait(false); }
            catch { /* Stream already broken — nothing more we can do */ }
        }
        catch (JournalMismatchException ex)
        {
            // Retryable, not terminal: the journal no longer matches the deployed handler code,
            // and redeploying the code the journal was written by must recover the invocation —
            // which an OutputCommand failure would forbid.
            outcome = InvocationOutcome.Error;
            await ReportJournalMismatchAsync(sm, ex, logger, activity).ConfigureAwait(false);
        }
        catch (SuspensionException)
        {
            outcome = InvocationOutcome.Suspended;
            // The input stream closed while the handler awaited a durable result — suspend.
            Log.InvocationSuspending(logger, sm.InvocationId);
            try { await sm.SuspendAsync(CancellationToken.None).ConfigureAwait(false); }
            catch { /* Stream already broken — nothing more we can do */ }
        }
        catch (OperationCanceledException) when (sm.InputClosed && !ct.IsCancellationRequested)
        {
            outcome = InvocationOutcome.Suspended;
            // The poisoned durable wait surfaced wrapped as a cancellation (e.g. user code
            // converted the SuspensionException). Input EOF means no completion can ever
            // arrive, so this is still a suspension, not a failure.
            Log.InvocationSuspending(logger, sm.InvocationId);
            try { await sm.SuspendAsync(CancellationToken.None).ConfigureAwait(false); }
            catch { /* Stream already broken — nothing more we can do */ }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            outcome = InvocationOutcome.Cancelled;
            Log.InvocationCancelled(logger, sm.InvocationId);
            // Best effort: end the body with a retryable ErrorMessage so the response stays
            // protocol-well-formed. On Lambda the body is returned as HTTP 200 — without a
            // terminal frame the runtime would classify it as a protocol error instead of a
            // clean retry, defeating the graceful-abort margin.
            try { await sm.FailAsync(500, "The invocation attempt was cancelled", CancellationToken.None).ConfigureAwait(false); }
            catch { /* Stream already broken — nothing more we can do */ }
        }
        catch (ProtocolException ex)
        {
            Log.ProtocolError(logger, ex, sm.InvocationId);
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            try { await sm.FailAsync(500, ex.Message, CancellationToken.None).ConfigureAwait(false); }
            catch { /* Stream already broken */ }
        }
        catch (Exception ex)
        {
            Log.InvocationFailed(logger, ex, sm.InvocationId);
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
                catch (OperationCanceledException ex)
                {
                    Log.IncomingReaderStopped(logger, ex, sm.InvocationId);
                }
                catch (Exception ex)
                {
                    // The reader faulted (e.g. a trailing malformed frame) after the invocation
                    // outcome was already decided and written. Log it — rethrowing here would
                    // discard the completed response (on Lambda: turn success into a retry).
                    Log.IncomingReaderFailed(logger, ex, sm.InvocationId);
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
        InvocationStateMachine sm, JournalMismatchException mismatch, ILogger logger, Activity? activity)
    {
        Log.JournalMismatch(logger, sm.InvocationId, mismatch.JournalIndex, mismatch.Message);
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

    private static Activity? StartActivity(
        ServiceDefinition service, HandlerDefinition handler,
        IReadOnlyDictionary<string, string> headers, string invocationId, string? traceParent, string? traceState)
    {
        // No listeners (the production default without tracing) — skip the header lookup
        // and name formatting entirely instead of allocating per invocation.
        if (!ActivitySource.HasListeners())
            return null;

        var activity = ActivitySource.StartActivity(
            handler.GetActivityDisplayName(service.Name),
            ActivityKind.Server,
            FindParentContext(headers, traceParent, traceState));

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
    ///     input. The default value, when neither sent one, leaves the span under the current activity.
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