using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Google.Protobuf;
using Restate.Sdk.Internal.Serde;
using Gen = Restate.Sdk.Internal.Protocol.Generated;

namespace Restate.Sdk.Internal.Protocol;

/// <summary>
///     Adapter between Google.Protobuf generated classes and the SDK's internal types.
///     All protobuf encoding/decoding goes through this single class.
/// </summary>
[SkipLocalsInit]
internal static class ProtobufCodec
{
    // ── Serialization helpers ──────────────────────────────────────────

    /// <summary>
    ///     Calculates the serialized size of a protobuf message.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int CalculateSize(IMessage message) => message.CalculateSize();

    /// <summary>
    ///     Serializes a protobuf message into the given span.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void WriteTo(IMessage message, Span<byte> destination)
    {
        message.WriteTo(destination);
    }

    // ── Parsing (incoming messages → SDK types) ───────────────────────

    public static StartMessageFields ParseStartMessage(ReadOnlySpan<byte> payload)
    {
        var msg = Gen.StartMessage.Parser.ParseFrom(payload);

        // Always build the state map — a partial map still resolves the keys it contains
        // locally. partial_state only tells whether absence from the map is definitive.
        Dictionary<string, ReadOnlyMemory<byte>>? eagerState = null;
        if (msg.StateMap.Count > 0)
        {
            eagerState = new Dictionary<string, ReadOnlyMemory<byte>>(msg.StateMap.Count);
            foreach (var entry in msg.StateMap)
                eagerState[entry.Key.ToStringUtf8()] = entry.Value.Memory;
        }

        return new StartMessageFields(
            msg.Id.ToByteArray(),
            msg.DebugId,
            msg.Key.Length > 0 ? msg.Key : null,
            msg.KnownEntries,
            msg.RandomSeed,
            eagerState,
            msg.PartialState,
            msg.HasScope ? msg.Scope : null,
            msg.HasLimitKey ? msg.LimitKey : null,
            msg.HasIdempotencyKey ? msg.IdempotencyKey : null);
    }

    public static (ReadOnlyMemory<byte> Input, Dictionary<string, string>? Headers) ParseInputCommand(ReadOnlySpan<byte> payload)
    {
        var msg = Gen.InputCommandMessage.Parser.ParseFrom(payload);

        ReadOnlyMemory<byte> input = msg.Value is not null ? msg.Value.Content.Memory : ReadOnlyMemory<byte>.Empty;

        Dictionary<string, string>? headers = null;
        if (msg.Headers.Count > 0)
        {
            headers = new Dictionary<string, string>(msg.Headers.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var h in msg.Headers)
                headers[h.Key] = h.Value;
        }

        return (input, headers);
    }

    public static CompletionNotification ParseCompletionNotification(ReadOnlySpan<byte> payload)
    {
        // Use NotificationTemplate for unified parsing of all notification types.
        var n = Gen.NotificationTemplate.Parser.ParseFrom(payload);

        ReadOnlyMemory<byte>? value = null;
        ushort? failureCode = null;
        string? failureMessage = null;
        var isVoid = false;
        string? invocationId = null;

        switch (n.ResultCase)
        {
            case Gen.NotificationTemplate.ResultOneofCase.Void:
                isVoid = true;
                break;
            case Gen.NotificationTemplate.ResultOneofCase.Value:
                value = n.Value.Content.Memory;
                break;
            case Gen.NotificationTemplate.ResultOneofCase.Failure:
                failureCode = (ushort)n.Failure.Code;
                failureMessage = n.Failure.Message;
                break;
            case Gen.NotificationTemplate.ResultOneofCase.InvocationId:
                invocationId = n.InvocationId;
                break;
            case Gen.NotificationTemplate.ResultOneofCase.StateKeys:
                // Convert protobuf StateKeys (repeated bytes) to JSON string[] for SDK consumption.
                var keys = new string[n.StateKeys.Keys.Count];
                for (var i = 0; i < keys.Length; i++)
                    keys[i] = n.StateKeys.Keys[i].ToStringUtf8();
                value = (ReadOnlyMemory<byte>)JsonSerializer.SerializeToUtf8Bytes(
                    keys, SdkJsonContext.Default.StringArray);
                break;
        }

        return new CompletionNotification(n.CompletionId, value, failureCode, failureMessage, isVoid, invocationId);
    }

    public static SignalNotification ParseSignalNotification(ReadOnlySpan<byte> payload)
    {
        var msg = Gen.SignalNotificationMessage.Parser.ParseFrom(payload);

        uint? idx = null;
        string? name = null;
        ReadOnlyMemory<byte>? value = null;
        ushort? failureCode = null;
        string? failureMessage = null;
        var isVoid = false;

        if (msg.SignalIdCase == Gen.SignalNotificationMessage.SignalIdOneofCase.Idx)
            idx = msg.Idx;
        else if (msg.SignalIdCase == Gen.SignalNotificationMessage.SignalIdOneofCase.Name)
            name = msg.Name;

        switch (msg.ResultCase)
        {
            case Gen.SignalNotificationMessage.ResultOneofCase.Void:
                isVoid = true;
                break;
            case Gen.SignalNotificationMessage.ResultOneofCase.Value:
                value = msg.Value.Content.Memory;
                break;
            case Gen.SignalNotificationMessage.ResultOneofCase.Failure:
                failureCode = (ushort)msg.Failure.Code;
                failureMessage = msg.Failure.Message;
                break;
        }

        return new SignalNotification(idx, name, value, failureCode, failureMessage, isVoid);
    }

    /// <summary>
    ///     Returns whether a replayed command message carries a completion id
    ///     (<c>result_completion_id</c>, or <c>invocation_id_notification_idx</c> for one-way calls)
    ///     that <see cref="ParseCommandCompletionId" /> can extract.
    /// </summary>
    public static bool CommandHasCompletionId(MessageType type)
    {
        return type switch
        {
            MessageType.GetLazyStateCommand or
                MessageType.GetLazyStateKeysCommand or
                MessageType.GetPromiseCommand or
                MessageType.PeekPromiseCommand or
                MessageType.CompletePromiseCommand or
                MessageType.SleepCommand or
                MessageType.CallCommand or
                MessageType.OneWayCallCommand or
                MessageType.RunCommand or
                MessageType.AttachInvocationCommand or
                MessageType.GetInvocationOutputCommand => true,
            _ => false
        };
    }

    /// <summary>
    ///     Extracts the completion id from a replayed command payload. For completable commands this
    ///     is <c>result_completion_id</c> (field 11); for one-way calls it is
    ///     <c>invocation_id_notification_idx</c> (field 10). Replayed results are keyed by this id
    ///     in the notification stream — the command payload itself never contains the result value.
    /// </summary>
    /// <exception cref="ProtocolException">The command type does not carry a completion id.</exception>
    public static uint ParseCommandCompletionId(MessageType type, ReadOnlySpan<byte> payload)
    {
        return type switch
        {
            MessageType.GetLazyStateCommand =>
                Gen.GetLazyStateCommandMessage.Parser.ParseFrom(payload).ResultCompletionId,
            MessageType.GetLazyStateKeysCommand =>
                Gen.GetLazyStateKeysCommandMessage.Parser.ParseFrom(payload).ResultCompletionId,
            MessageType.GetPromiseCommand =>
                Gen.GetPromiseCommandMessage.Parser.ParseFrom(payload).ResultCompletionId,
            MessageType.PeekPromiseCommand =>
                Gen.PeekPromiseCommandMessage.Parser.ParseFrom(payload).ResultCompletionId,
            MessageType.CompletePromiseCommand =>
                Gen.CompletePromiseCommandMessage.Parser.ParseFrom(payload).ResultCompletionId,
            MessageType.SleepCommand =>
                Gen.SleepCommandMessage.Parser.ParseFrom(payload).ResultCompletionId,
            MessageType.CallCommand =>
                Gen.CallCommandMessage.Parser.ParseFrom(payload).ResultCompletionId,
            MessageType.OneWayCallCommand =>
                Gen.OneWayCallCommandMessage.Parser.ParseFrom(payload).InvocationIdNotificationIdx,
            MessageType.RunCommand =>
                Gen.RunCommandMessage.Parser.ParseFrom(payload).ResultCompletionId,
            MessageType.AttachInvocationCommand =>
                Gen.AttachInvocationCommandMessage.Parser.ParseFrom(payload).ResultCompletionId,
            MessageType.GetInvocationOutputCommand =>
                Gen.GetInvocationOutputCommandMessage.Parser.ParseFrom(payload).ResultCompletionId,
            _ => throw new ProtocolException($"Command {type} does not carry a completion id")
        };
    }

    /// <summary>
    ///     Extracts <c>invocation_id_notification_idx</c> (field 10) from a replayed
    ///     <c>CallCommand</c> payload: the completion id the invocation id of the called
    ///     invocation was — or will be — delivered under.
    /// </summary>
    public static uint ParseCallInvocationIdIndex(ReadOnlySpan<byte> payload)
    {
        return Gen.CallCommandMessage.Parser.ParseFrom(payload).InvocationIdNotificationIdx;
    }

    /// <summary>
    ///     Extracts the embedded state value from a replayed <c>GetEagerStateCommand</c> payload.
    ///     Returns <c>null</c> when the command recorded a void result (state key absent).
    /// </summary>
    public static ReadOnlyMemory<byte>? ParseEagerStateValue(ReadOnlySpan<byte> payload)
    {
        var msg = Gen.GetEagerStateCommandMessage.Parser.ParseFrom(payload);
        return msg.ResultCase == Gen.GetEagerStateCommandMessage.ResultOneofCase.Value
            ? msg.Value.Content.Memory
            : null;
    }

    /// <summary>
    ///     Extracts the embedded state keys from a replayed <c>GetEagerStateKeysCommand</c> payload.
    /// </summary>
    public static string[] ParseEagerStateKeys(ReadOnlySpan<byte> payload)
    {
        var msg = Gen.GetEagerStateKeysCommandMessage.Parser.ParseFrom(payload);
        if (msg.Value is null || msg.Value.Keys.Count == 0)
            return [];

        var keys = new string[msg.Value.Keys.Count];
        for (var i = 0; i < keys.Length; i++)
            keys[i] = msg.Value.Keys[i].ToStringUtf8();
        return keys;
    }

    /// <summary>
    ///     Extracts the identifying fields of a replayed command payload — the ones replay
    ///     compares against the operation the handler is performing (see
    ///     <see cref="CommandFields" />). Commands with nothing identifying of their own
    ///     (ClearAllState, the state-keys reads) and non-replayable messages parse to
    ///     <see cref="CommandFields.None" />, so they never report a difference.
    ///     Only called while replaying.
    /// </summary>
    public static CommandFields ParseCommandFields(MessageType type, ReadOnlySpan<byte> payload)
    {
        switch (type)
        {
            case MessageType.RunCommand:
                return new CommandFields { Name = Gen.RunCommandMessage.Parser.ParseFrom(payload).Name };

            case MessageType.SleepCommand:
                return new CommandFields { Name = Gen.SleepCommandMessage.Parser.ParseFrom(payload).Name };

            case MessageType.CallCommand:
                {
                    var msg = Gen.CallCommandMessage.Parser.ParseFrom(payload);
                    return new CommandFields
                    {
                        ServiceName = msg.ServiceName,
                        HandlerName = msg.HandlerName,
                        Key = msg.Key,
                        Scope = msg.Scope,
                        LimitKey = msg.LimitKey
                    };
                }

            case MessageType.OneWayCallCommand:
                {
                    // invoke_time is deliberately not read: a delayed send replayed at another
                    // wall-clock time records a different one and is still the same operation.
                    var msg = Gen.OneWayCallCommandMessage.Parser.ParseFrom(payload);
                    return new CommandFields
                    {
                        ServiceName = msg.ServiceName,
                        HandlerName = msg.HandlerName,
                        Key = msg.Key,
                        Scope = msg.Scope,
                        LimitKey = msg.LimitKey
                    };
                }

            case MessageType.GetLazyStateCommand:
                return new CommandFields
                {
                    Key = Gen.GetLazyStateCommandMessage.Parser.ParseFrom(payload).Key.ToStringUtf8()
                };

            case MessageType.GetEagerStateCommand:
                return new CommandFields
                {
                    Key = Gen.GetEagerStateCommandMessage.Parser.ParseFrom(payload).Key.ToStringUtf8()
                };

            case MessageType.SetStateCommand:
                return new CommandFields
                {
                    Key = Gen.SetStateCommandMessage.Parser.ParseFrom(payload).Key.ToStringUtf8()
                };

            case MessageType.ClearStateCommand:
                return new CommandFields
                {
                    Key = Gen.ClearStateCommandMessage.Parser.ParseFrom(payload).Key.ToStringUtf8()
                };

            case MessageType.GetPromiseCommand:
                return new CommandFields { Key = Gen.GetPromiseCommandMessage.Parser.ParseFrom(payload).Key };

            case MessageType.PeekPromiseCommand:
                return new CommandFields { Key = Gen.PeekPromiseCommandMessage.Parser.ParseFrom(payload).Key };

            case MessageType.CompletePromiseCommand:
                return new CommandFields { Key = Gen.CompletePromiseCommandMessage.Parser.ParseFrom(payload).Key };

            case MessageType.CompleteAwakeableCommand:
                return new CommandFields
                {
                    Target = Gen.CompleteAwakeableCommandMessage.Parser.ParseFrom(payload).AwakeableId
                };

            case MessageType.AttachInvocationCommand:
                return new CommandFields
                {
                    Target = Gen.AttachInvocationCommandMessage.Parser.ParseFrom(payload).InvocationId
                };

            case MessageType.GetInvocationOutputCommand:
                return new CommandFields
                {
                    Target = Gen.GetInvocationOutputCommandMessage.Parser.ParseFrom(payload).InvocationId
                };

            case MessageType.SendSignalCommand:
                {
                    var msg = Gen.SendSignalCommandMessage.Parser.ParseFrom(payload);
                    return new CommandFields
                    {
                        Target = msg.TargetInvocationId,
                        SignalName = msg.SignalIdCase == Gen.SendSignalCommandMessage.SignalIdOneofCase.Name
                            ? msg.Name
                            : null,
                        SignalIndex = msg.SignalIdCase == Gen.SendSignalCommandMessage.SignalIdOneofCase.Idx
                            ? msg.Idx
                            : null
                    };
                }

            default:
                return CommandFields.None;
        }
    }

    // ── Factory methods for outgoing commands ─────────────────────────

    public static Gen.RunCommandMessage CreateRunCommand(string name, uint completionId)
    {
        var msg = new Gen.RunCommandMessage { ResultCompletionId = completionId };
        if (!string.IsNullOrEmpty(name)) msg.Name = name;
        return msg;
    }

    public static Gen.ProposeRunCompletionMessage CreateRunProposal(uint completionId, ReadOnlySpan<byte> value)
    {
        return new Gen.ProposeRunCompletionMessage
        {
            ResultCompletionId = completionId,
            Value = ByteString.CopyFrom(value)
        };
    }

    public static Gen.ProposeRunCompletionMessage CreateRunProposalFailure(uint completionId, uint code, string message)
    {
        return new Gen.ProposeRunCompletionMessage
        {
            ResultCompletionId = completionId,
            Failure = new Gen.Failure { Code = code, Message = message }
        };
    }

    /// <summary>
    ///     Creates a CallCommandMessage. The optional idempotency key (field 6), scope (field 7)
    ///     and limit key (field 8) are omitted entirely when null.
    /// </summary>
    public static Gen.CallCommandMessage CreateCallCommand(
        string service, string handler, string? key,
        ReadOnlySpan<byte> parameter, uint completionId, uint invocationIdNotificationIdx,
        string? idempotencyKey = null, string? scope = null, string? limitKey = null)
    {
        var msg = new Gen.CallCommandMessage
        {
            ServiceName = service,
            HandlerName = handler,
            ResultCompletionId = completionId,
            InvocationIdNotificationIdx = invocationIdNotificationIdx
        };
        if (!parameter.IsEmpty) msg.Parameter = ByteString.CopyFrom(parameter);
        if (key is not null) msg.Key = key;
        if (idempotencyKey is not null) msg.IdempotencyKey = idempotencyKey;
        if (scope is not null) msg.Scope = scope;
        if (limitKey is not null) msg.LimitKey = limitKey;
        return msg;
    }

    /// <summary>
    ///     Creates a OneWayCallCommandMessage. The optional idempotency key (field 7), scope
    ///     (field 8) and limit key (field 9) are omitted entirely when null.
    /// </summary>
    public static Gen.OneWayCallCommandMessage CreateSendCommand(
        string service, string handler, string? key,
        ReadOnlySpan<byte> parameter, ulong invokeTime, string? idempotencyKey, uint notificationIdx,
        string? scope = null, string? limitKey = null)
    {
        var msg = new Gen.OneWayCallCommandMessage
        {
            ServiceName = service,
            HandlerName = handler,
            InvocationIdNotificationIdx = notificationIdx
        };
        if (!parameter.IsEmpty) msg.Parameter = ByteString.CopyFrom(parameter);
        if (invokeTime > 0) msg.InvokeTime = invokeTime;
        if (key is not null) msg.Key = key;
        if (idempotencyKey is not null) msg.IdempotencyKey = idempotencyKey;
        if (scope is not null) msg.Scope = scope;
        if (limitKey is not null) msg.LimitKey = limitKey;
        return msg;
    }

    /// <summary>
    ///     Creates an OutputCommandMessage. Always sets the Value oneof even when content is empty.
    /// </summary>
    public static Gen.OutputCommandMessage CreateOutputCommand(ReadOnlySpan<byte> content)
    {
        return new Gen.OutputCommandMessage
        {
            Value = new Gen.Value { Content = ByteString.CopyFrom(content) }
        };
    }

    public static Gen.OutputCommandMessage CreateOutputFailure(uint code, string message)
    {
        return new Gen.OutputCommandMessage
        {
            Failure = new Gen.Failure { Code = code, Message = message }
        };
    }

    public static Gen.SleepCommandMessage CreateSleepCommand(ulong wakeUpTime, uint completionId)
    {
        return new Gen.SleepCommandMessage
        {
            WakeUpTime = wakeUpTime,
            ResultCompletionId = completionId
        };
    }

    /// <summary>
    ///     Creates a GetLazyStateCommand. The optional entry name (field 12) is omitted entirely
    ///     when null or empty, so an unnamed read encodes exactly as it did before names existed.
    /// </summary>
    public static Gen.GetLazyStateCommandMessage CreateGetStateCommand(string key, uint completionId,
        string? name = null)
    {
        var msg = new Gen.GetLazyStateCommandMessage
        {
            Key = ByteString.CopyFromUtf8(key),
            ResultCompletionId = completionId
        };
        if (!string.IsNullOrEmpty(name)) msg.Name = name;
        return msg;
    }

    /// <summary>
    ///     Creates a SetStateCommand. The optional entry name (field 12) is omitted entirely when
    ///     null or empty.
    /// </summary>
    public static Gen.SetStateCommandMessage CreateSetStateCommand(string key, ReadOnlySpan<byte> value,
        string? name = null)
    {
        var msg = new Gen.SetStateCommandMessage
        {
            Key = ByteString.CopyFromUtf8(key),
            Value = new Gen.Value { Content = ByteString.CopyFrom(value) }
        };
        if (!string.IsNullOrEmpty(name)) msg.Name = name;
        return msg;
    }

    /// <summary>
    ///     Creates a ClearStateCommand. The optional entry name (field 12) is omitted entirely
    ///     when null or empty.
    /// </summary>
    public static Gen.ClearStateCommandMessage CreateClearStateCommand(string key, string? name = null)
    {
        var msg = new Gen.ClearStateCommandMessage
        {
            Key = ByteString.CopyFromUtf8(key)
        };
        if (!string.IsNullOrEmpty(name)) msg.Name = name;
        return msg;
    }

    /// <summary>
    ///     Creates a ClearAllStateCommand. The optional entry name (field 12) is omitted entirely
    ///     when null or empty.
    /// </summary>
    public static Gen.ClearAllStateCommandMessage CreateClearAllStateCommand(string? name = null)
    {
        var msg = new Gen.ClearAllStateCommandMessage();
        if (!string.IsNullOrEmpty(name)) msg.Name = name;
        return msg;
    }

    /// <summary>
    ///     Creates a GetLazyStateKeysCommand. The optional entry name (field 12) is omitted
    ///     entirely when null or empty.
    /// </summary>
    public static Gen.GetLazyStateKeysCommandMessage CreateGetStateKeysCommand(uint completionId, string? name = null)
    {
        var msg = new Gen.GetLazyStateKeysCommandMessage
        {
            ResultCompletionId = completionId
        };
        if (!string.IsNullOrEmpty(name)) msg.Name = name;
        return msg;
    }

    /// <summary>
    ///     Creates a GetEagerStateCommand recording a state read resolved from the locally known
    ///     state map. The result is embedded in the command itself: the Value oneof when the key
    ///     is present, the Void oneof when it is definitively absent (<paramref name="value" /> null).
    ///     The optional entry name (field 12) is omitted entirely when null or empty.
    /// </summary>
    public static Gen.GetEagerStateCommandMessage CreateGetEagerStateCommand(string key, ReadOnlyMemory<byte>? value,
        string? name = null)
    {
        var msg = new Gen.GetEagerStateCommandMessage { Key = ByteString.CopyFromUtf8(key) };
        if (value is not null)
            msg.Value = new Gen.Value { Content = ByteString.CopyFrom(value.Value.Span) };
        else
            msg.Void = new Gen.Void();
        if (!string.IsNullOrEmpty(name)) msg.Name = name;
        return msg;
    }

    /// <summary>
    ///     Creates a GetEagerStateKeysCommand recording a state-keys read resolved from the locally
    ///     known (complete) state map. The keys are embedded in the command itself. The optional
    ///     entry name (field 12) is omitted entirely when null or empty.
    /// </summary>
    public static Gen.GetEagerStateKeysCommandMessage CreateGetEagerStateKeysCommand(string[] keys, string? name = null)
    {
        var stateKeys = new Gen.StateKeys();
        for (var i = 0; i < keys.Length; i++)
            stateKeys.Keys.Add(ByteString.CopyFromUtf8(keys[i]));
        var msg = new Gen.GetEagerStateKeysCommandMessage { Value = stateKeys };
        if (!string.IsNullOrEmpty(name)) msg.Name = name;
        return msg;
    }

    public static Gen.CompleteAwakeableCommandMessage CreateCompleteAwakeableSuccess(string id, ReadOnlySpan<byte> value)
    {
        return new Gen.CompleteAwakeableCommandMessage
        {
            AwakeableId = id,
            Value = new Gen.Value { Content = ByteString.CopyFrom(value) }
        };
    }

    public static Gen.CompleteAwakeableCommandMessage CreateCompleteAwakeableFailure(string id, uint code, string reason)
    {
        return new Gen.CompleteAwakeableCommandMessage
        {
            AwakeableId = id,
            Failure = new Gen.Failure { Code = code, Message = reason }
        };
    }

    public static Gen.GetPromiseCommandMessage CreateGetPromiseCommand(string name, uint completionId)
    {
        return new Gen.GetPromiseCommandMessage
        {
            Key = name,
            ResultCompletionId = completionId
        };
    }

    public static Gen.PeekPromiseCommandMessage CreatePeekPromiseCommand(string name, uint completionId)
    {
        return new Gen.PeekPromiseCommandMessage
        {
            Key = name,
            ResultCompletionId = completionId
        };
    }

    public static Gen.CompletePromiseCommandMessage CreateCompletePromiseSuccess(
        string name, ReadOnlySpan<byte> value, uint completionId)
    {
        return new Gen.CompletePromiseCommandMessage
        {
            Key = name,
            CompletionValue = new Gen.Value { Content = ByteString.CopyFrom(value) },
            ResultCompletionId = completionId
        };
    }

    public static Gen.CompletePromiseCommandMessage CreateCompletePromiseFailure(
        string name, uint code, string reason, uint completionId)
    {
        return new Gen.CompletePromiseCommandMessage
        {
            Key = name,
            CompletionFailure = new Gen.Failure { Code = code, Message = reason },
            ResultCompletionId = completionId
        };
    }

    public static Gen.AttachInvocationCommandMessage CreateAttachInvocationCommand(string invocationId, uint completionId)
    {
        return new Gen.AttachInvocationCommandMessage
        {
            InvocationId = invocationId,
            ResultCompletionId = completionId
        };
    }

    public static Gen.GetInvocationOutputCommandMessage CreateGetInvocationOutputCommand(string invocationId, uint completionId)
    {
        return new Gen.GetInvocationOutputCommandMessage
        {
            InvocationId = invocationId,
            ResultCompletionId = completionId
        };
    }

    /// <summary>
    ///     Creates an ErrorMessage. <paramref name="behavior" /> (V7, field 9) tells the runtime
    ///     what to do with the failed invocation; the default RETRY is wire value 0 — it is not
    ///     serialized and matches the behavior of all previous protocol versions.
    ///     <paramref name="relatedCommandIndex" /> (field 4), when given, names the journal
    ///     command the failure belongs to. <paramref name="relatedRunName" /> says that it is a run, and which.
    /// </summary>
    public static Gen.ErrorMessage CreateErrorMessage(uint code, string message,
        Gen.ErrorBehavior behavior = Gen.ErrorBehavior.Retry, uint? relatedCommandIndex = null,
        string? relatedRunName = null)
    {
        var msg = new Gen.ErrorMessage
        {
            Code = code,
            Message = message,
            Behavior = behavior
        };

        if (relatedCommandIndex is { } index)
            msg.RelatedCommandIndex = index;

        if (relatedRunName is not null)
        {
            msg.RelatedCommandName = relatedRunName;
            msg.RelatedCommandType = (uint)MessageType.RunCommand;
        }

        return msg;
    }

    /// <summary>
    ///     Creates a SuspensionMessage in the encoding of the negotiated protocol version:
    ///     V5/V6 fill the legacy <c>waiting_completions</c>/<c>waiting_signals</c> lists,
    ///     V7 wraps the same ids in an <c>awaiting_on</c> Future — a flat leaf with
    ///     FIRST_COMPLETED semantics, so any resolvable id wakes the invocation.
    /// </summary>
    public static Gen.SuspensionMessage CreateSuspensionMessage(
        ServiceProtocolVersion version, List<int> completionIds, List<int> signalIds, List<string> namedSignals)
    {
        var msg = new Gen.SuspensionMessage();

        if (version >= ServiceProtocolVersion.V7)
        {
            var future = new Gen.Future { CombinatorType = Gen.CombinatorType.FirstCompleted };
            for (var i = 0; i < completionIds.Count; i++)
                future.WaitingCompletions.Add((uint)completionIds[i]);
            for (var i = 0; i < signalIds.Count; i++)
                future.WaitingSignals.Add((uint)signalIds[i]);
            for (var i = 0; i < namedSignals.Count; i++)
                future.WaitingNamedSignals.Add(namedSignals[i]);
            msg.AwaitingOn = future;
        }
        else
        {
            for (var i = 0; i < completionIds.Count; i++)
                msg.WaitingCompletions.Add((uint)completionIds[i]);
            for (var i = 0; i < signalIds.Count; i++)
                msg.WaitingSignals.Add((uint)signalIds[i]);
            for (var i = 0; i < namedSignals.Count; i++)
                msg.WaitingNamedSignals.Add(namedSignals[i]);
        }

        return msg;
    }

    /// <summary>
    ///     Creates a SendSignalCommandMessage with the CANCEL built-in signal
    ///     to cancel a running invocation identified by its invocation ID.
    /// </summary>
    public static Gen.SendSignalCommandMessage CreateCancelInvocationCommand(string targetInvocationId)
    {
        return new Gen.SendSignalCommandMessage
        {
            TargetInvocationId = targetInvocationId,
            Idx = 1, // BuiltInSignal.CANCEL = 1
            Void = new Gen.Void()
        };
    }

    /// <summary>
    ///     Creates a SendSignalCommandMessage resolving a signal on another invocation. The signal
    ///     is addressed by name (field 3) or by index (field 2) — exactly one of them.
    /// </summary>
    public static Gen.SendSignalCommandMessage CreateResolveSignalCommand(
        string targetInvocationId, string? name, uint? index, ReadOnlySpan<byte> value)
    {
        var msg = CreateSignalTarget(targetInvocationId, name, index);
        msg.Value = new Gen.Value { Content = ByteString.CopyFrom(value) };
        return msg;
    }

    /// <summary>
    ///     Creates a SendSignalCommandMessage rejecting a signal on another invocation: the
    ///     awaiting handler sees the failure (field 6) as a terminal error.
    /// </summary>
    public static Gen.SendSignalCommandMessage CreateRejectSignalCommand(
        string targetInvocationId, string? name, uint? index, uint code, string reason)
    {
        var msg = CreateSignalTarget(targetInvocationId, name, index);
        msg.Failure = new Gen.Failure { Code = code, Message = reason };
        return msg;
    }

    private static Gen.SendSignalCommandMessage CreateSignalTarget(
        string targetInvocationId, string? name, uint? index)
    {
        var msg = new Gen.SendSignalCommandMessage { TargetInvocationId = targetInvocationId };
        if (name is not null)
            msg.Name = name;
        else if (index is not null)
            msg.Idx = index.Value;
        else
            throw new ArgumentException("A signal must be addressed by name or by index.", nameof(name));

        return msg;
    }
}
