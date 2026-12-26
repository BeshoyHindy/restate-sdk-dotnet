using System.Text.Json;
using Google.Protobuf;
using Restate.Sdk.Internal.Protocol;
using Gen = Restate.Sdk.Internal.Protocol.Generated;

namespace Restate.Sdk.Tests.Wire;

/// <summary>One protocol frame: an 8-byte header and its payload.</summary>
internal readonly record struct Frame(MessageType Type, byte[] Payload)
{
    public static Frame Of(MessageType type, IMessage message)
    {
        return new Frame(type, message.ToByteArray());
    }

    public byte[] Encode()
    {
        var bytes = new byte[MessageHeader.Size + Payload.Length];
        MessageHeader.Create(Type, MessageFlags.None, (uint)Payload.Length).Write(bytes);
        Payload.CopyTo(bytes, MessageHeader.Size);
        return bytes;
    }

    /// <summary>Splits a whole response body into frames, and throws when it ends inside one.</summary>
    public static List<Frame> ParseAll(ReadOnlySpan<byte> body)
    {
        var frames = new List<Frame>();
        while (body.Length > 0)
        {
            if (body.Length < MessageHeader.Size)
                throw new FormatException("The response ended inside a frame header.");
            var header = MessageHeader.Read(body);
            body = body[MessageHeader.Size..];
            if (header.Length > body.Length)
                throw new FormatException($"The response ended inside a {header.Type} frame.");
            frames.Add(new Frame(header.Type, body[..(int)header.Length].ToArray()));
            body = body[(int)header.Length..];
        }

        return frames;
    }
}

/// <summary>
///     What the server keeps for one invocation. Commands are appended as they are received, a
///     proposed run result becomes a completion, a call gets the id of the invocation it started,
///     and the next attempt replays all of it in that order.
/// </summary>
internal sealed class ServerJournal
{
    private readonly List<Frame> _entries = [];

    /// <param name="input">The input of the invocation, sent as JSON.</param>
    public ServerJournal(string input)
    {
        _entries.Add(Frame.Of(MessageType.InputCommand, new Gen.InputCommandMessage { Value = Json(input) }));
    }

    public string Key { get; init; } = "";

    /// <summary>The version of the protocol that the server speaks.</summary>
    public int Version { get; set; } = 7;

    public string ContentType => $"application/vnd.restate.invocation.v{Version}";

    /// <summary>The headers the server adds to the HTTP request of every attempt.</summary>
    public Dictionary<string, string> RequestHeaders { get; } = [];

    /// <summary>
    ///     How the last attempt ended: <c>output "json"</c>, <c>failed 409</c>, <c>error 570</c>,
    ///     <c>suspended</c>, or <c>none</c> when it wrote no last frame.
    /// </summary>
    public string Outcome { get; private set; } = "none";

    /// <summary>The last error of an attempt that Restate tries again, or null.</summary>
    public Gen.ErrorMessage? Error { get; private set; }

    /// <summary>The message the invocation failed with, or null.</summary>
    public string? FailureMessage { get; private set; }

    /// <summary>The commands whose result wakes the invocation the last attempt suspended.</summary>
    public string WaitsFor { get; private set; } = "";

    /// <summary>The recorded commands after the input, a run by its name: <c>Call Run(undo)</c>.</summary>
    public string Commands => string.Join(" ", _entries.Skip(1).Where(entry => entry.Type.IsCommand()).Select(Describe));

    /// <summary>Whether the result of a run is recorded.</summary>
    public bool HasRunResult => _entries.Exists(entry => entry.Type == MessageType.RunCompletion);

    public static Gen.Value Json<T>(T value)
    {
        return new Gen.Value { Content = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(value)) };
    }

    /// <summary>Adds a header the original caller sent, which the server stores with the input.</summary>
    public void AddCallerHeader(string name, string value)
    {
        var input = Gen.InputCommandMessage.Parser.ParseFrom(_entries[0].Payload);
        input.Headers.Add(new Gen.Header { Key = name, Value = value });
        _entries[0] = Frame.Of(MessageType.InputCommand, input);
    }

    /// <summary>The start of an attempt: the StartMessage and the whole journal.</summary>
    public byte[] BeginAttempt()
    {
        Outcome = "none";
        var start = Frame.Of(MessageType.Start, new Gen.StartMessage
        {
            Id = ByteString.CopyFromUtf8("wire-invocation"),
            DebugId = "wire-invocation",
            KnownEntries = (uint)_entries.Count,
            RandomSeed = 7,
            Key = Key
        });
        return [.. start.Encode(), .. _entries.SelectMany(entry => entry.Encode())];
    }

    /// <summary>
    ///     Records one frame the SDK wrote. Returns the notification the server answers it with
    ///     while the request is open, or null.
    /// </summary>
    public Frame? Record(Frame frame)
    {
        switch (frame.Type)
        {
            case MessageType.ProposeRunCompletion:
                var proposal = Gen.ProposeRunCompletionMessage.Parser.ParseFrom(frame.Payload);
                var completion = new Gen.NotificationTemplate { CompletionId = proposal.ResultCompletionId };
                if (proposal.Failure is { } failure)
                    completion.Failure = failure;
                else
                    completion.Value = new Gen.Value { Content = proposal.Value };
                return Add(MessageType.RunCompletion, completion);
            case MessageType.CallCommand:
                _entries.Add(frame);
                var call = Gen.CallCommandMessage.Parser.ParseFrom(frame.Payload);
                return Add(MessageType.CallInvocationIdCompletion, new Gen.NotificationTemplate
                {
                    CompletionId = call.InvocationIdNotificationIdx,
                    InvocationId = "inv_child"
                });
            case MessageType.OutputCommand:
                _entries.Add(frame);
                var output = Gen.OutputCommandMessage.Parser.ParseFrom(frame.Payload);
                FailureMessage = output.Failure?.Message;
                Outcome = output.Failure is { } failed
                    ? $"failed {failed.Code}"
                    : $"output {output.Value.Content.ToStringUtf8()}";
                return null;
            case MessageType.Error:
                Error = Gen.ErrorMessage.Parser.ParseFrom(frame.Payload);
                Outcome = $"error {Error.Code}";
                return null;
            case MessageType.Suspension:
                Outcome = "suspended";
                var suspension = Gen.SuspensionMessage.Parser.ParseFrom(frame.Payload);
                var completionIds = suspension.AwaitingOn?.WaitingCompletions ?? suspension.WaitingCompletions;
                WaitsFor = string.Join(" ", _entries
                    .Where(entry => ProtobufCodec.CommandHasCompletionId(entry.Type) && completionIds.Contains(
                        ProtobufCodec.ParseCommandCompletionId(entry.Type, entry.Payload)))
                    .Select(Describe));
                return null;
            case MessageType.End:
                return null;
            default:
                if (!frame.Type.IsCommand())
                    throw new FormatException($"The SDK never writes a {frame.Type} frame.");
                _entries.Add(frame);
                return null;
        }
    }

    /// <summary>Completes the last sleep.</summary>
    public Frame FinishSleep()
    {
        return Add(MessageType.SleepCompletion, new Gen.NotificationTemplate
        {
            CompletionId = Gen.SleepCommandMessage.Parser.ParseFrom(Last(MessageType.SleepCommand).Payload)
                .ResultCompletionId,
            Void = new Gen.Void()
        });
    }

    /// <summary>Completes the last call with a value.</summary>
    public Frame FinishCall(string value)
    {
        return Add(MessageType.CallCompletion, new Gen.NotificationTemplate
        {
            CompletionId = Gen.CallCommandMessage.Parser.ParseFrom(Last(MessageType.CallCommand).Payload)
                .ResultCompletionId,
            Value = Json(value)
        });
    }

    /// <summary>Completes the last call with a failure.</summary>
    public Frame FailCall(string message)
    {
        return Add(MessageType.CallCompletion, new Gen.NotificationTemplate
        {
            CompletionId = Gen.CallCommandMessage.Parser.ParseFrom(Last(MessageType.CallCommand).Payload)
                .ResultCompletionId,
            Failure = new Gen.Failure { Code = 500, Message = message }
        });
    }

    /// <summary>Resolves an awakeable; the first one a handler creates has index 17.</summary>
    public Frame ResolveAwakeable(uint index, string value)
    {
        return Add(MessageType.SignalNotification, new Gen.SignalNotificationMessage { Idx = index, Value = Json(value) });
    }

    /// <summary>Rejects an awakeable.</summary>
    public Frame RejectAwakeable(uint index, string reason)
    {
        return Add(MessageType.SignalNotification, new Gen.SignalNotificationMessage
        {
            Idx = index,
            Failure = new Gen.Failure { Code = 500, Message = reason }
        });
    }

    /// <summary>Cancels the invocation.</summary>
    public Frame Cancel()
    {
        return Add(MessageType.SignalNotification, new Gen.SignalNotificationMessage { Idx = 1, Void = new Gen.Void() });
    }

    /// <summary>Removes the output, so that another attempt replays the handler to its end.</summary>
    public void RemoveOutput()
    {
        _entries.RemoveAll(entry => entry.Type == MessageType.OutputCommand);
    }

    /// <summary>Appends an entry a test needs without having the SDK write it.</summary>
    public Frame Add(MessageType type, IMessage message)
    {
        var frame = Frame.Of(type, message);
        _entries.Add(frame);
        return frame;
    }

    private Frame Last(MessageType type)
    {
        return _entries.Last(entry => entry.Type == type);
    }

    private static string Describe(Frame command)
    {
        return command.Type == MessageType.RunCommand
            ? $"Run({Gen.RunCommandMessage.Parser.ParseFrom(command.Payload).Name})"
            : command.Type.ToString().Replace("Command", "", StringComparison.Ordinal);
    }
}
