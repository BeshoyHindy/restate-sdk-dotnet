using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Google.Protobuf;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Restate.Sdk.Internal.Journal;
using Restate.Sdk.Internal.Protocol;
using Restate.Sdk.Internal.Serde;

namespace Restate.Sdk.Internal.StateMachine;

[UnconditionalSuppressMessage("AOT",
    "IL2026:RequiresUnreferencedCode",
    Justification = "JSON serialization is AOT-safe when users register a source-generated JsonSerializerContext.")]
[UnconditionalSuppressMessage("AOT",
    "IL3050:RequiresDynamicCode",
    Justification = "JSON serialization is AOT-safe when users register a source-generated JsonSerializerContext.")]
[SkipLocalsInit]
internal sealed partial class InvocationStateMachine : IDisposable
{
    private static readonly IReadOnlyDictionary<string, string> EmptyHeaders = FrozenDictionary<string, string>.Empty;
    private static readonly JsonWriterOptions WriterOptions = new() { SkipValidation = true };

    // One clock for all three managers: a combinator may be handed waits settled through
    // different managers (a call raced against a signal), and their results have to be
    // comparable to replay the branch the original attempt took.
    private readonly ArrivalClock _arrivals = new();
    private readonly CompletionManager<int> _completions;
    private readonly CompletionManager<int> _signalCompletions;

    // Signals the handler awaits by name rather than by index. Keyed by the name the runtime
    // echoes back in SignalNotification, so a named signal resolves the same way an indexed one
    // does — including notifications replayed ahead of the handler.
    private readonly CompletionManager<string> _namedSignals;
    private readonly InvocationJournal _journal = new();
    private readonly ProtocolReader _reader;
    private readonly SuspensionNotice _suspension;

    // Signal indices 0-16 are reserved for protocol built-in signals (SIGNAL_UNKNOWN = 0,
    // CANCEL = 1, the rest held back for future built-ins); user signals (awakeables) start
    // at 17, matching the official SDKs. Allocating from 0 would collide with the reserved
    // range: a runtime CANCEL signal would resolve a user awakeable with fabricated data.
    internal const int CancelSignalIndex = 1;
    internal const int FirstUserSignalIndex = 17;
    private int _nextSignalIndex = FirstUserSignalIndex;

    // Next completion id for live commands. Completion ids are SDK-chosen opaque keys echoed
    // back by the runtime in notifications. On resume, StartAsync seeds this past every id
    // found in the replayed command prefix so live commands never collide with replayed ones.
    private uint _nextCompletionId;

    // Reusable buffer for serialization — avoids allocating ArrayBufferWriter<byte> per call.
    // The returned ReadOnlyMemory is only valid until the next Serialize call.
    // Only the handler's own operations use it: a step that ends beside them has SerializeToArray.
    private readonly ArrayBufferWriter<byte> _serializeBuffer = new(256);
    private readonly ProtocolWriter _writer;
    private Dictionary<string, ReadOnlyMemory<byte>>? _initialState;

    // True when the StartMessage state map is partial: only the keys it contains are locally
    // known; absence from the map is NOT definitive and must fall back to a lazy state read.
    private bool _stateIsPartial;

    // Reusable Utf8JsonWriter — avoids allocating a new writer per Serialize call.
    // Reset() is called before each use to point at _serializeBuffer.
    private Utf8JsonWriter? _jsonWriter;

    // Steps end on the thread pool while the handler goes on, so every frame of
    // the attempt is written under this gate. It shuts with the last frame, because the host uses the
    // response writer again for another request.
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _flushing = new(1, 1);
    private bool _shut;

    // Under the gate as well: the frames written while the pipe still flushes. A pipe must not be written to
    // then. Kestrel can repeat bytes, or stop sending until it is flushed again.
    private readonly Queue<(MessageType Type, byte[] Payload)> _heldFrames = new();
    private bool _pipeFlushes;

    // Under the gate as well: whether something waits for a flush, and how many waits of the handler for
    // Restate go on. The headers of the response are the first to be flushed.
    private bool _unflushed = true;
    private int _waits;
    private CancellationToken _requestAborted;

    // Whether the code that asks runs inside the closure of a step.
    private static readonly AsyncLocal<bool> InsideRun = new();

    // Under the gate as well: the steps that execute, the suspension that waits for them, and
    // the position among the results at which the waits were given up, or 0.
    private int _executingRuns;
    private bool _hostStopping;
    private bool _runsGivenUp;
    private bool _suspending;
    private TaskCompletionSource? _lastRunEnded;
    private long _waitsGivenUpAt;

    // Under the gate as well: the steps that failed in this attempt, for the error that Restate gets.
    private List<FailedRun>? _failedRuns;

    private sealed record FailedRun(Exception Error, string Name, uint Index);

    // Tracks ArrayPool rentals from CopyToPooled for batch return on Dispose.
    private List<byte[]>? _rentedBuffers;

    // When true, durable operations (Run/Call/Sleep) start opt-in child activities.
    private readonly bool _enableOperationActivities;

    public InvocationStateMachine(ProtocolReader reader, ProtocolWriter writer,
        JsonSerializerOptions? jsonOptions = null, ILogger? logger = null,
        ServiceProtocolVersion negotiatedVersion = ServiceProtocolVersion.V6,
        bool enableOperationActivities = false)
    {
        _reader = reader;
        _writer = writer;

        _suspension = new SuspensionNotice(UntilRunsEndAsync);
        _completions = new CompletionManager<int>(_arrivals, _suspension);
        _signalCompletions = new CompletionManager<int>(_arrivals, _suspension, firstDeliveryWins: true);
        _namedSignals = new CompletionManager<string>(_arrivals, _suspension);

        JsonOptions = jsonOptions ?? JsonSerde.SerializerOptions;
        Logger = logger ?? NullLogger.Instance;
        NegotiatedVersion = negotiatedVersion;
        _enableOperationActivities = enableOperationActivities;
    }

    public InvocationState State { get; private set; } = InvocationState.WaitingStart;

    /// <summary>
    ///     The service protocol version negotiated from the request content type.
    ///     Determines version-dependent wire encodings (e.g. the SuspensionMessage shape).
    /// </summary>
    public ServiceProtocolVersion NegotiatedVersion { get; }

    /// <summary>
    ///     True once the request input stream has reached EOF. After that point no completion
    ///     or signal can ever arrive, so pending durable waits are poisoned with
    ///     <see cref="SuspensionException" /> and the invocation suspends.
    /// </summary>
    public bool InputClosed { get; private set; }

    /// <summary>Whether the request broke before its end, so that Restate gets nothing more from this attempt.</summary>
    public bool ConnectionLost { get; private set; }

    /// <summary>Whether a wait that cannot end in this attempt threw into the handler, so the attempt has to suspend.</summary>
    public bool ToldToSuspend => _suspension.Given;

    /// <summary>The service and the handler of the invocation, for the log.</summary>
    public string ServiceName { get; init; } = "";

    public string HandlerName { get; init; } = "";

    public string InvocationId { get; private set; } = "";

    public byte[] RawInvocationId { get; private set; } = [];

    public string Key { get; private set; } = "";

    public ulong RandomSeed { get; private set; }

    /// <summary>
    ///     The scope this invocation was called within (StartMessage V7 field 10), or null.
    ///     Captured for diagnostics; no public API is built on top of it yet.
    /// </summary>
    public string? Scope { get; private set; }

    /// <summary>
    ///     The concurrency limit key of this invocation (StartMessage V7 field 11), or null.
    ///     Only meaningful when <see cref="Scope" /> is set.
    /// </summary>
    public string? LimitKey { get; private set; }

    /// <summary>
    ///     The idempotency key this invocation was submitted with (StartMessage V7 field 12), or null.
    /// </summary>
    public string? IdempotencyKey { get; private set; }

    public JsonSerializerOptions JsonOptions { get; }

    public bool IsReplaying => _journal.IsReplaying;

    /// <summary>Number of journal commands recorded for this invocation so far.</summary>
    public int JournalCommandCount => _journal.Count;

    /// <summary>
    ///     Number of journal entries the server replayed at start (<c>known_entries</c>): commands,
    ///     including the input command, and notifications. Greater than 1 means this attempt replayed prior progress.
    /// </summary>
    public int ReplayedCommandCount => _journal.KnownEntries;

    // Lazy headers: raw pairs stored on parse, FrozenDictionary built only on first access.
    private Dictionary<string, string>? _rawHeaders;
    private IReadOnlyDictionary<string, string>? _headers;
    public IReadOnlyDictionary<string, string> Headers =>
        _headers ??= _rawHeaders is not null
            ? _rawHeaders.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase)
            : EmptyHeaders;

    public ILogger Logger { get; }

    public void Dispose()
    {
        PoisonWaits();
        _journal.Dispose();
        _jsonWriter?.Dispose();

        if (_rentedBuffers is not null)
        {
            foreach (var buf in _rentedBuffers)
                ArrayPool<byte>.Shared.Return(buf);
            _rentedBuffers = null;
        }

        State = InvocationState.Closed;
    }

    /// <summary>
    ///     Copies serialized bytes to a pooled buffer, tracked for batch return on Dispose.
    ///     Use instead of .ToArray() when the source references the reusable _serializeBuffer.
    /// </summary>
    private ReadOnlyMemory<byte> CopyToPooled(ReadOnlyMemory<byte> source)
    {
        var rented = ArrayPool<byte>.Shared.Rent(source.Length);
        source.Span.CopyTo(rented);
        (_rentedBuffers ??= new List<byte[]>(8)).Add(rented);
        return rented.AsMemory(0, source.Length);
    }

    /// <summary>
    ///     Starts an opt-in child activity for a durable operation (Run/Call/Sleep).
    ///     Returns null unless per-operation activities are enabled AND a listener is attached
    ///     to the <c>Restate.Sdk</c> source — zero cost on the hot path when off.
    ///     Replay branches never start activities: no user code executes during replay.
    /// </summary>
    private Activity? StartOperationActivity(string name)
    {
        return _enableOperationActivities && InvocationHandler.ActivitySource.HasListeners()
            ? InvocationHandler.ActivitySource.StartActivity(name)
            : null;
    }

    public void Initialize(string invocationId, string key, ulong randomSeed,
        int knownEntries, Dictionary<string, ReadOnlyMemory<byte>>? initialState = null,
        bool stateIsPartial = false) =>
        Initialize(invocationId, [], key, randomSeed, knownEntries, initialState, stateIsPartial);

    public void Initialize(string invocationId, byte[] rawInvocationId, string key, ulong randomSeed,
        int knownEntries,
        Dictionary<string, ReadOnlyMemory<byte>>? initialState = null,
        bool stateIsPartial = false)
    {
        if (State != InvocationState.WaitingStart)
            ThrowInvalidState(State, "initialize");

        InvocationId = invocationId;
        RawInvocationId = rawInvocationId;
        Key = key;
        RandomSeed = NegotiatedVersion >= ServiceProtocolVersion.V6
            ? randomSeed
            : DeriveRandomSeed(rawInvocationId, invocationId);
        _initialState = initialState;
        _stateIsPartial = stateIsPartial;
        _journal.Initialize(knownEntries);
        State = knownEntries > 0 ? InvocationState.Replaying : InvocationState.Processing;

        if (State == InvocationState.Replaying)
            Log.ReplayStarted(Logger, InvocationId, knownEntries);
    }

    /// <summary>
    ///     Derives a random seed from the invocation id for streams below V6, where
    ///     <c>StartMessage.random_seed</c> does not exist and every invocation would otherwise
    ///     share the sequence of seed 0. The derivation is the shared core's fallback: SHA-256 of
    ///     the raw invocation id, read as a big-endian 64-bit integer. Streams that carry no raw
    ///     id (the id is only on the wire from the StartMessage) hash the UTF-8 bytes of the
    ///     debug id instead. Both are stable across processes and machines, so a replay of the
    ///     same invocation always derives the same seed.
    /// </summary>
    private static ulong DeriveRandomSeed(byte[] rawInvocationId, string invocationId)
    {
        Span<byte> digest = stackalloc byte[32];
        if (rawInvocationId.Length > 0)
            SHA256.HashData(rawInvocationId, digest);
        else
            SHA256.HashData(Encoding.UTF8.GetBytes(invocationId), digest);

        return BinaryPrimitives.ReadUInt64BigEndian(digest);
    }

    /// <summary>Allocates the next completion id for a live command.</summary>
    private uint NextCompletionId() => _nextCompletionId++;

    private void EnsureActive()
    {
        // The outcome of this attempt is decided, so its catch and finally blocks must have no effect.
        if (JournalMismatch is { } mismatch)
            throw mismatch;
        if (ToldToSuspend)
            throw new SuspensionException(_suspension);

        if (State is InvocationState.WaitingStart or InvocationState.Suspended or InvocationState.Closed)
            ThrowInvalidState(State, "perform operations");
    }

    [DoesNotReturn]
    private static void ThrowInvalidState(InvocationState state, string operation)
    {
        throw new InvalidOperationException($"Cannot {operation} in state {state}");
    }

    /// <summary>
    ///     Writes a command from a Google.Protobuf IMessage, serializing directly into the protocol
    ///     writer's buffer. Writes nothing once the attempt has ended.
    /// </summary>
    private void WriteCommand(MessageType type, IMessage message)
    {
        lock (_gate)
        {
            if (_shut)
                return;
            WriteFrame(type, message);
            if (_waits == 0)
                return;
        }

        // The handler may write nothing else that is flushed before its wait ends.
        FlushInBackground();
    }

    /// <summary>
    ///     Marks the start of a wait of the handler for Restate. What the handler wrote is flushed, because
    ///     the result may depend on it. A command written during the wait is flushed at once.
    /// </summary>
    internal void BeginWait()
    {
        lock (_gate)
        {
            _waits++;
            if (!_unflushed)
                return;
        }

        FlushInBackground();
    }

    internal void EndWait()
    {
        lock (_gate)
        {
            _waits--;
        }
    }

    private void FlushInBackground()
    {
        // A lost connection fails the flush, and it ends the wait as well.
        var flush = FlushAsync(_requestAborted);
        if (!flush.IsCompletedSuccessfully)
            flush.AsTask().Observed();
    }

    /// <summary>
    ///     Writes and flushes the frame that ends the attempt, followed by an End frame unless it is a
    ///     suspension, and shuts the gate.
    /// </summary>
    private async ValueTask WriteLastAsync(MessageType type, IMessage message, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_shut)
                return;
            _shut = true;
            WriteFrame(type, message);
            if (type != MessageType.Suspension)
                WriteFrame(MessageType.End, null);
        }

        await FlushAsync(true, ct).ConfigureAwait(false);
    }

    /// <summary>Lets no more frames through. The attempt may have ended without a last frame.</summary>
    internal void Shut()
    {
        lock (_gate)
        {
            _shut = true;
        }
    }

    private void WriteFrame(MessageType type, IMessage? message)
    {
        _unflushed = true;
        var size = message?.CalculateSize() ?? 0;
        Log.WritingCommand(Logger, InvocationId, type, size);

        // Not past the frames that a failed flush left behind.
        if (_pipeFlushes || _heldFrames.Count > 0)
        {
            _heldFrames.Enqueue((type, message?.ToByteArray() ?? []));
            return;
        }

        var memory = _writer.GetPayloadMemory(type, MessageFlags.None, size);
        message?.WriteTo(memory.Span[..size]);
        _writer.AdvancePayload(size);
    }

    internal ValueTask FlushAsync(CancellationToken ct)
    {
        return FlushAsync(false, ct);
    }

    private async ValueTask FlushAsync(bool lastFrame, CancellationToken ct)
    {
        // One at a time: a pipe refuses a flush while another one is pending.
        await _flushing.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ValueTask<FlushResult> flush;
            lock (_gate)
            {
                if (!_unflushed || (_shut && !lastFrame))
                    return;
                while (_heldFrames.TryDequeue(out var frame))
                    _writer.WriteMessage(frame.Type, frame.Payload);
                Log.Flushing(Logger, InvocationId);
                flush = _writer.FlushAsync(ct);
                _pipeFlushes = !flush.IsCompleted;
                _unflushed = false;
            }

            await flush.ConfigureAwait(false);
            Log.FlushCompleted(Logger, InvocationId);
        }
        finally
        {
            lock (_gate)
            {
                _pipeFlushes = false;
            }

            _flushing.Release();
        }
    }

    private Utf8JsonWriter GetJsonWriter()
    {
        _serializeBuffer.ResetWrittenCount();
        if (_jsonWriter is null)
            _jsonWriter = new Utf8JsonWriter(_serializeBuffer, WriterOptions);
        else
            _jsonWriter.Reset(_serializeBuffer);
        return _jsonWriter;
    }

    /// <summary>Serializes a value using generic <see cref="JsonSerializer" /> — no boxing, AOT-safe.</summary>
    private ReadOnlyMemory<byte> Serialize<T>(T value)
    {
        var writer = GetJsonWriter();
        JsonSerializer.Serialize(writer, value, JsonOptions);
        writer.Flush();
        return _serializeBuffer.WrittenMemory;
    }

    /// <summary>
    ///     Serializes like <see cref="Serialize{T}" /> but not into the shared buffer, for code that
    ///     runs beside the handler.
    /// </summary>
    private byte[] SerializeToArray<T>(T value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer, WriterOptions);
        JsonSerializer.Serialize(writer, value, JsonOptions);
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>Deserializes a value using generic <see cref="JsonSerializer" /> — no typeof, AOT-safe.</summary>
    internal T Deserialize<T>(ReadOnlyMemory<byte> data)
    {
        if (data.IsEmpty) return default!;
        return StoredJson.Read<T>(data.Span, JsonOptions);
    }

    /// <summary>
    ///     Serializes an object value. Used for untyped Call/Send where request is <c>object?</c>.
    ///     With source-generated <c>JsonSerializerContext</c>, this resolves the type at runtime
    ///     but uses the generated serializer — AOT-safe when all types are registered.
    /// </summary>
    internal ReadOnlyMemory<byte> SerializeObject(object? value)
    {
        return SerializeAs(value, null);
    }

    /// <summary>Serializes the result of a handler. The type is the declared one, when the handler tells it.</summary>
    internal ReadOnlyMemory<byte> SerializeResult(object? value, Type? declaredType)
    {
        return SerializeAs(value, value is null || declaredType is null
            ? null
            : PolymorphicJson.UseBase(declaredType, value.GetType(), JsonOptions));
    }

    private ReadOnlyMemory<byte> SerializeAs(object? value, JsonTypeInfo? baseType)
    {
        if (value is null)
            return ReadOnlyMemory<byte>.Empty;
        var writer = GetJsonWriter();
        if (baseType is not null)
            JsonSerializer.Serialize(writer, value, baseType);
        else
            JsonSerializer.Serialize(writer, value, value.GetType(), JsonOptions);
        writer.Flush();
        return _serializeBuffer.WrittenMemory;
    }

    /// <summary>
    ///     Serializes a value using a typed serde or falls back to the default JSON serializer.
    ///     Returns bytes that are valid until the next Serialize call.
    /// </summary>
    internal ReadOnlyMemory<byte> SerializeWithSerde<T>(T value, ISerde<T>? serde)
    {
        if (serde is not null)
        {
            _serializeBuffer.ResetWrittenCount();
            serde.Serialize(_serializeBuffer, value);
            return _serializeBuffer.WrittenMemory;
        }

        return Serialize(value);
    }
}