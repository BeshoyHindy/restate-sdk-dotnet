using System.IO.Pipelines;
using Google.Protobuf;
using Microsoft.Extensions.Logging;
using Restate.Sdk.Internal;
using Restate.Sdk.Internal.Protocol;
using Restate.Sdk.Internal.StateMachine;
using Gen = Restate.Sdk.Internal.Protocol.Generated;

namespace Restate.Sdk.Tests.Observability;

/// <summary>
///     Verifies the replay-aware logger backing <c>ctx.Logger</c>: output suppressed during
///     replay, enabled after, scope delegation, and the invocation-id scope spanning the
///     handler execution when driven through <see cref="InvocationHandler" />.
/// </summary>
public class ReplayAwareLoggerTests
{
    /// <summary>
    ///     Creates a state machine primed with <paramref name="knownEntries" /> replay entries.
    ///     Consuming a replayed no-result command (e.g. SetState) completes the replay.
    /// </summary>
    private static InvocationStateMachine CreateSm(int knownEntries)
    {
        var inbound = new Pipe();
        var outbound = new Pipe();
        var sm = new InvocationStateMachine(
            new ProtocolReader(inbound.Reader), new ProtocolWriter(outbound.Writer));
        sm.Initialize("inv-1", "", 0, knownEntries);
        return sm;
    }

    /// <summary>
    ///     Creates a state machine resumed on a journal of input + one SetState command, so that
    ///     re-traversing that command completes the replay.
    /// </summary>
    private static async Task<InvocationStateMachine> CreateResumedSmAsync()
    {
        var inbound = new Pipe();
        var outbound = new Pipe();
        var sm = new InvocationStateMachine(
            new ProtocolReader(inbound.Reader), new ProtocolWriter(outbound.Writer));

        await WriteFrameAsync(inbound.Writer, MessageType.Start, new Gen.StartMessage
        {
            Id = ByteString.CopyFromUtf8("inv-1"),
            DebugId = "inv-1",
            KnownEntries = 2
        }.ToByteArray());
        await WriteFrameAsync(inbound.Writer, MessageType.InputCommand, new Gen.InputCommandMessage
        {
            Value = new Gen.Value { Content = ByteString.Empty }
        }.ToByteArray());
        await WriteFrameAsync(inbound.Writer, MessageType.SetStateCommand,
            ProtobufCodec.CreateSetStateCommand("key", ReadOnlySpan<byte>.Empty).ToByteArray());

        await sm.StartAsync(CancellationToken.None);
        return sm;
    }

    private static async Task WriteFrameAsync(PipeWriter writer, MessageType type, byte[] payload)
    {
        var header = new byte[MessageHeader.Size];
        MessageHeader.Create(type, MessageFlags.None, (uint)payload.Length).Write(header);
        await writer.WriteAsync(header);
        await writer.WriteAsync(payload);
    }

    [Fact]
    public void IsEnabled_ReturnsFalse_WhileReplaying()
    {
        var inner = new CapturingLogger();
        using var sm = CreateSm(knownEntries: 1);
        var logger = new ReplayAwareLogger(inner, sm);

        Assert.False(logger.IsEnabled(LogLevel.Critical));

        LogInfo(logger, "suppressed");
        Assert.Empty(inner.Entries);
    }

    [Fact]
    public async Task Log_FlowsToInner_AfterReplayCompletes()
    {
        var inner = new CapturingLogger();
        using var sm = await CreateResumedSmAsync();
        var logger = new ReplayAwareLogger(inner, sm);

        LogInfo(logger, "suppressed");
        sm.SetState("key", 1); // Consumes the last replay entry — replay completes.

        Assert.True(logger.IsEnabled(LogLevel.Information));
        LogInfo(logger, "visible");

        var entry = Assert.Single(inner.Entries);
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Equal("visible", entry.Message);
    }

    [Fact]
    public void IsEnabled_RespectsInnerLoggerLevel()
    {
        var inner = new CapturingLogger { MinimumLevel = LogLevel.Warning };
        using var sm = CreateSm(knownEntries: 0);
        var logger = new ReplayAwareLogger(inner, sm);

        Assert.False(logger.IsEnabled(LogLevel.Debug));
        Assert.True(logger.IsEnabled(LogLevel.Error));
    }

    [Fact]
    public void BeginScope_DelegatesToInner_EvenDuringReplay()
    {
        var inner = new CapturingLogger();
        using var sm = CreateSm(knownEntries: 1);
        var logger = new ReplayAwareLogger(inner, sm);

        using (logger.BeginScope("my-scope"))
        {
            Assert.Equal("my-scope", Assert.Single(inner.ActiveScopes));
        }

        Assert.Empty(inner.ActiveScopes);
    }

    [Fact]
    public void InvocationLogScope_CarriesInvocationIdServiceAndHandler()
    {
        var scope = new InvocationLogScope("inv-42", "Orders", "Submit");

        Assert.Equal([new("InvocationId", "inv-42"), new("Service", "Orders"), new("Handler", "Submit")], scope);
        Assert.Equal("InvocationId:inv-42 Service:Orders Handler:Submit", scope.ToString());
        Assert.Throws<ArgumentOutOfRangeException>(() => scope[3]);
    }

    [Fact]
    public async Task CtxLogger_EndToEnd_LogsWithInvocationIdScope()
    {
        var factory = new CapturingLoggerFactory();
        var handler = new InvocationHandler(factory);

        await ObservabilityTestDriver.DriveAsync<ObsLoggingService>(
            "LogSomething", "input", handler, "obs-log-1");

        var entry = Assert.Single(factory.Logger.Entries, e => e.Message == "hello from handler");
        var scope = Assert.Single(entry.Scopes.OfType<InvocationLogScope>());
        Assert.Equal("InvocationId:obs-log-1 Service:ObsLogging Handler:LogSomething", scope.ToString());
    }

    /// <summary>Logs via the ILogger interface directly — CA1848 forbids extension methods here.</summary>
    private static void LogInfo(ILogger logger, string message)
    {
        logger.Log(LogLevel.Information, default, message, null, static (state, _) => state);
    }

    /// <summary>
    ///     Minimal capturing logger: records entries with the scopes active at log time.
    ///     Lock-guarded because in the end-to-end test the SDK's concurrent incoming-message
    ///     reader logs to this same instance (the factory returns it for every category)
    ///     while the handler thread logs through <c>ctx.Logger</c>.
    /// </summary>
    private sealed class CapturingLogger : ILogger
    {
        private readonly Lock _sync = new();

        public List<(LogLevel Level, string Message, List<object?> Scopes)> Entries { get; } = [];
        public List<object?> ActiveScopes { get; } = [];
        public LogLevel MinimumLevel { get; init; } = LogLevel.Trace;

        public IDisposable BeginScope<TState>(TState state) where TState : notnull
        {
            lock (_sync)
            {
                ActiveScopes.Add(state);
            }

            return new Scope(this, state);
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return logLevel >= MinimumLevel;
        }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            lock (_sync)
            {
                Entries.Add((logLevel, message, [.. ActiveScopes]));
            }
        }

        private sealed class Scope(CapturingLogger owner, object state) : IDisposable
        {
            public void Dispose()
            {
                lock (owner._sync)
                {
                    owner.ActiveScopes.Remove(state);
                }
            }
        }
    }

    private sealed class CapturingLoggerFactory : ILoggerFactory
    {
        public CapturingLogger Logger { get; } = new();

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public ILogger CreateLogger(string categoryName)
        {
            return Logger;
        }

        public void Dispose()
        {
        }
    }
}
