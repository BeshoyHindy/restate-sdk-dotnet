using Microsoft.Extensions.Logging;
using Restate.Sdk.Internal.Protocol;

namespace Restate.Sdk.Internal;

internal static partial class Log
{
    [LoggerMessage(EventId = 1, Level = LogLevel.Information,
        Message = "Invocation started: service={Service}, handler={Handler}, invocationId={InvocationId}")]
    public static partial void InvocationStarted(ILogger logger, string service, string handler, string invocationId);

    [LoggerMessage(EventId = 2, Level = LogLevel.Information,
        Message = "Invocation completed: invocationId={InvocationId}")]
    public static partial void InvocationCompleted(ILogger logger, string invocationId);

    [LoggerMessage(EventId = 3, Level = LogLevel.Error,
        Message = "Invocation failed: service={Service}, handler={Handler}, invocationId={InvocationId}")]
    public static partial void InvocationFailed(
        ILogger logger, Exception exception, string service, string handler, string invocationId);

    [LoggerMessage(EventId = 4, Level = LogLevel.Debug,
        Message = "Replay started: invocationId={InvocationId}, knownEntries={KnownEntries}")]
    public static partial void ReplayStarted(ILogger logger, string invocationId, int knownEntries);

    [LoggerMessage(EventId = 5, Level = LogLevel.Debug, Message = "Replay completed: invocationId={InvocationId}")]
    public static partial void ReplayCompleted(ILogger logger, string invocationId);

    [LoggerMessage(EventId = 6, Level = LogLevel.Debug,
        Message = "Side effect executed: name={Name}, invocationId={InvocationId}")]
    public static partial void SideEffectExecuted(ILogger logger, string name, string invocationId);

    [LoggerMessage(EventId = 7, Level = LogLevel.Warning,
        Message = "Terminal exception: service={Service}, handler={Handler}, invocationId={InvocationId}, " +
                  "code={Code}, error={Error}")]
    public static partial void TerminalException(ILogger logger, Exception exception, string service, string handler,
        string invocationId, ushort code, string error);

    [LoggerMessage(EventId = 8, Level = LogLevel.Error,
        Message = "Protocol error: service={Service}, handler={Handler}, invocationId={InvocationId}")]
    public static partial void ProtocolError(
        ILogger logger, Exception exception, string service, string handler, string invocationId);

    [LoggerMessage(EventId = 9, Level = LogLevel.Warning,
        Message = "The connection to Restate was lost after {Elapsed}, so Restate does not get the result of this " +
                  "attempt: service={Service}, handler={Handler}, invocationId={InvocationId}. Likely reasons: the " +
                  "abort timeout of Restate cut off a long step, somebody killed or paused the invocation, Restate " +
                  "was restarted, or this service was stopped before a step had ended.")]
    public static partial void ConnectionLost(ILogger logger, Exception? exception, TimeSpan elapsed, string service,
        string handler, string invocationId);

    [LoggerMessage(EventId = 10, Level = LogLevel.Trace,
        Message = "Incoming message reader stopped: invocationId={InvocationId}")]
    public static partial void IncomingReaderStopped(ILogger logger, Exception exception, string invocationId);

    [LoggerMessage(EventId = 11, Level = LogLevel.Information,
        Message = "Invocation suspending: invocationId={InvocationId}")]
    public static partial void InvocationSuspending(ILogger logger, string invocationId);

    [LoggerMessage(EventId = 12, Level = LogLevel.Warning,
        Message = "Restate sent a message that the SDK cannot read: " +
                  "service={Service}, handler={Handler}, invocationId={InvocationId}")]
    public static partial void IncomingReaderFailed(
        ILogger logger, Exception exception, string service, string handler, string invocationId);

    [LoggerMessage(EventId = 13, Level = LogLevel.Information,
        Message = "Invocation cancellation requested by the runtime: invocationId={InvocationId}")]
    public static partial void InvocationCancelRequested(ILogger logger, string invocationId);

    [LoggerMessage(EventId = 14, Level = LogLevel.Error,
        Message = "Journal mismatch: service={Service}, handler={Handler}, invocationId={InvocationId}, " +
                  "journalIndex={JournalIndex}, detail={Detail}")]
    public static partial void JournalMismatch(
        ILogger logger, string service, string handler, string invocationId, int journalIndex, string detail);

    [LoggerMessage(EventId = 15, Level = LogLevel.Warning,
        Message = "Request identity verification is disabled: no identity keys are configured, so any client " +
                  "that can reach this endpoint can invoke its handlers. Configure WithIdentityKeys(...) with the " +
                  "public keys printed by restate-server to accept only signed requests.")]
    public static partial void IdentityVerificationDisabled(ILogger logger);

    [LoggerMessage(EventId = 16, Level = LogLevel.Warning,
        Message = "The input cannot be read, so the invocation fails: " +
                  "service={Service}, handler={Handler}, invocationId={InvocationId}")]
    public static partial void InputUnreadable(
        ILogger logger, Exception exception, string service, string handler, string invocationId);

    [LoggerMessage(EventId = 17, Level = LogLevel.Warning,
        Message = "A request failed the identity check and got 401: {Reason}. " +
                  "More requests with the same reason are not logged for a minute.")]
    public static partial void RequestRefused(ILogger logger, string reason);

    [LoggerMessage(EventId = 18, Level = LogLevel.Warning,
        Message = "Step '{Name}' failed on try {Attempt}, and its retry policy allows no more: " +
                  "service={Service}, handler={Handler}, invocationId={InvocationId}")]
    public static partial void StepGaveUp(ILogger logger, Exception exception, string name, int attempt,
        string service, string handler, string invocationId);

    [LoggerMessage(EventId = 19, Level = LogLevel.Warning,
        Message = "The AWS Lambda function ran out of time after {Elapsed}, so this attempt ends and Restate tries " +
                  "again: service={Service}, handler={Handler}, invocationId={InvocationId}. If this repeats, raise the " +
                  "timeout of the function.")]
    public static partial void FunctionTimedOut(ILogger logger, TimeSpan elapsed, string service, string handler,
        string invocationId);

    // --- Protocol diagnostics (Trace level, zero-overhead when disabled) ---

    [LoggerMessage(EventId = 100, Level = LogLevel.Trace,
        Message = "[{InvocationId}] Reading message from request stream...")]
    public static partial void ReadingMessage(ILogger logger, string invocationId);

    [LoggerMessage(EventId = 101, Level = LogLevel.Trace,
        Message = "[{InvocationId}] Read message: type={MessageType}, length={Length}")]
    public static partial void MessageRead(ILogger logger, string invocationId, MessageType messageType, uint length);

    [LoggerMessage(EventId = 102, Level = LogLevel.Trace,
        Message = "[{InvocationId}] Stream ended (no more messages)")]
    public static partial void StreamEnded(ILogger logger, string invocationId);

    [LoggerMessage(EventId = 103, Level = LogLevel.Trace,
        Message = "[{InvocationId}] Writing command: type={MessageType}, payloadLength={PayloadLength}")]
    public static partial void WritingCommand(ILogger logger, string invocationId, MessageType messageType, int payloadLength);

    [LoggerMessage(EventId = 104, Level = LogLevel.Trace,
        Message = "[{InvocationId}] Flushing response stream...")]
    public static partial void Flushing(ILogger logger, string invocationId);

    [LoggerMessage(EventId = 105, Level = LogLevel.Trace,
        Message = "[{InvocationId}] Flush completed")]
    public static partial void FlushCompleted(ILogger logger, string invocationId);

    [LoggerMessage(EventId = 106, Level = LogLevel.Trace,
        Message = "[{InvocationId}] Awaiting completion for entry {EntryIndex}")]
    public static partial void AwaitingCompletion(ILogger logger, string invocationId, int entryIndex);

    [LoggerMessage(EventId = 107, Level = LogLevel.Trace,
        Message = "[{InvocationId}] Completion received for entry {EntryIndex}")]
    public static partial void CompletionReceived(ILogger logger, string invocationId, int entryIndex);

    [LoggerMessage(EventId = 108, Level = LogLevel.Trace,
        Message = "[{InvocationId}] Notification: type={NotificationType}, entryIndex={EntryIndex}, isFailure={IsFailure}")]
    public static partial void NotificationReceived(ILogger logger, string invocationId, MessageType notificationType, int entryIndex, bool isFailure);

    [LoggerMessage(EventId = 109, Level = LogLevel.Trace,
        Message = "[{InvocationId}] State transition: {OldState} -> {NewState}")]
    public static partial void StateTransition(ILogger logger, string invocationId, string oldState, string newState);

    // A warning or a line at Debug: see RetryWarnings.
    [LoggerMessage(EventId = 110,
        Message = "Step '{Name}' failed on try {Attempt} and runs again in {Delay}: " +
                  "service={Service}, handler={Handler}, invocationId={InvocationId}")]
    public static partial void StepFailed(ILogger logger, LogLevel level, Exception exception, string name, int attempt,
        TimeSpan delay, string service, string handler, string invocationId);

    [LoggerMessage(EventId = 111, Level = LogLevel.Debug,
        Message = "[{InvocationId}] Cancelling invocation '{TargetInvocationId}'")]
    public static partial void CancellingInvocation(ILogger logger, string invocationId, string targetInvocationId);

    [LoggerMessage(EventId = 112, Level = LogLevel.Debug,
        Message = "[{InvocationId}] Input stream closed — poisoning pending durable waits")]
    public static partial void InputStreamClosed(ILogger logger, string invocationId);

    [LoggerMessage(EventId = 113, Level = LogLevel.Debug,
        Message = "[{InvocationId}] Suspending: pendingCompletions={PendingCompletions}, pendingSignals={PendingSignals}")]
    public static partial void InvocationSuspended(ILogger logger, string invocationId, int pendingCompletions, int pendingSignals);

    [LoggerMessage(EventId = 114, Level = LogLevel.Debug,
        Message = "[{InvocationId}] Side effect '{Name}' replayed without a stored completion — re-executing")]
    public static partial void SideEffectReExecuting(ILogger logger, string name, string invocationId);

    [LoggerMessage(EventId = 115, Level = LogLevel.Debug,
        Message = "[{InvocationId}] The host is stopping — suspending at the next durable wait")]
    public static partial void HostStopping(ILogger logger, string invocationId);
}