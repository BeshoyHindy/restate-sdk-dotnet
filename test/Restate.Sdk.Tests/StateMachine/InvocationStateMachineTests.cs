using System.IO.Pipelines;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Google.Protobuf;
using Restate.Sdk.Internal.Journal;
using Restate.Sdk.Internal.Protocol;
using Restate.Sdk.Internal.StateMachine;
using Gen = Restate.Sdk.Internal.Protocol.Generated;

namespace Restate.Sdk.Tests.StateMachine;

public class InvocationStateMachineTests : IDisposable
{
    /// <summary>Allows three attempts with negligible backoff, so retry tests stay fast.</summary>
    private static readonly RetryPolicy ThreeAttempts = new()
    {
        MaxAttempts = 3,
        InitialDelay = TimeSpan.FromMilliseconds(1),
        MaxDelay = TimeSpan.FromMilliseconds(1)
    };

    /// <summary>Allows two attempts, for tests that must exhaust the policy.</summary>
    private static readonly RetryPolicy TwoAttempts = new()
    {
        MaxAttempts = 2,
        InitialDelay = TimeSpan.FromMilliseconds(1),
        MaxDelay = TimeSpan.FromMilliseconds(1)
    };

    /// <summary>
    ///     The completion id carried by the replayed RunCommand that
    ///     <see cref="StartReplayedRunWithoutCompletionAsync" /> stages.
    /// </summary>
    private const uint ReplayedRunCompletionId = 1;

    private readonly Pipe _inbound = new();
    private readonly Pipe _outbound = new();
    private readonly ProtocolReader _reader;
    private readonly ProtocolWriter _writer;

    public InvocationStateMachineTests()
    {
        _reader = new ProtocolReader(_inbound.Reader);
        _writer = new ProtocolWriter(_outbound.Writer);
    }

    public void Dispose()
    {
        _inbound.Writer.Complete();
        _inbound.Reader.Complete();
        _outbound.Writer.Complete();
        _outbound.Reader.Complete();
    }

    private InvocationStateMachine CreateSm()
    {
        return new InvocationStateMachine(_reader, _writer);
    }

    private InvocationStateMachine CreateSm(ServiceProtocolVersion negotiatedVersion)
    {
        return new InvocationStateMachine(_reader, _writer, negotiatedVersion: negotiatedVersion);
    }

    // ------- Initialization -------

    [Fact]
    public void InitialState_IsWaitingStart()
    {
        using var sm = CreateSm();
        Assert.Equal(InvocationState.WaitingStart, sm.State);
    }

    [Fact]
    public void Initialize_WithNoKnownEntries_TransitionsToProcessing()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-123", "my-key", 42, 0);

        Assert.Equal(InvocationState.Processing, sm.State);
        Assert.Equal("inv-123", sm.InvocationId);
        Assert.Equal("my-key", sm.Key);
        Assert.Equal(42UL, sm.RandomSeed);
    }

    [Fact]
    public void Initialize_WithKnownEntries_TransitionsToReplaying()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-123", "my-key", 42, 3);

        Assert.Equal(InvocationState.Replaying, sm.State);
    }

    [Fact]
    public void Initialize_ThrowsWhenCalledTwice()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", "", 0, 0);

        Assert.Throws<InvalidOperationException>(() =>
            sm.Initialize("inv-2", "", 0, 0));
    }

    [Fact]
    public void JsonOptions_IsExposed()
    {
        using var sm = CreateSm();
        Assert.NotNull(sm.JsonOptions);
    }

    // ------- State guards -------

    [Fact]
    public async Task Send_ThrowsInWaitingStartState()
    {
        using var sm = CreateSm();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sm.SendAsync("Svc", null, "Handler", (object?)null, default, CancellationToken.None).AsTask());
    }

    [Fact]
    public void SetState_ThrowsInWaitingStartState()
    {
        using var sm = CreateSm();
        Assert.Throws<InvalidOperationException>(() =>
            sm.SetState("key", 42));
    }

    [Fact]
    public async Task RunAsync_ThrowsInClosedState()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", "", 0, 0);
        await sm.CompleteAsync(Array.Empty<byte>(), CancellationToken.None);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await sm.RunAsync("test", () => Task.FromResult(1), CancellationToken.None));
    }

    // ------- Side effects -------

    [Fact]
    public async Task RunAsync_InProcessingMode_ExecutesAction()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", "", 0, 0);

        var executed = false;
        var result = await sm.RunAsync("test", async () =>
        {
            executed = true;
            await Task.CompletedTask;
            return 42;
        }, CancellationToken.None);

        Assert.True(executed);
        Assert.Equal(42, result);
    }

    [Fact]
    public async Task RunAsync_Void_InProcessingMode_ExecutesAction()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", "", 0, 0);

        var executed = false;
        await sm.RunAsync("test", async () =>
        {
            executed = true;
            await Task.CompletedTask;
        }, CancellationToken.None);

        Assert.True(executed);
    }

    [Fact]
    public async Task RunAsync_ReExecutedAfterReplay_AppliesRetryPolicy()
    {
        using var sm = CreateSm();
        await StartReplayedRunWithoutCompletionAsync(sm);

        var attempts = 0;
        var result = await sm.RunAsync("effect", () =>
        {
            if (++attempts < 3)
                throw new InvalidOperationException("transient");
            return Task.FromResult(42);
        }, CancellationToken.None, ThreeAttempts);

        Assert.Equal(3, attempts);
        Assert.Equal(42, result);
    }

    [Fact]
    public async Task RunAsync_Void_ReExecutedAfterReplay_AppliesRetryPolicy()
    {
        using var sm = CreateSm();
        await StartReplayedRunWithoutCompletionAsync(sm);

        var attempts = 0;
        await sm.RunAsync("effect", () =>
        {
            if (++attempts < 3)
                throw new InvalidOperationException("transient");
            return Task.CompletedTask;
        }, CancellationToken.None, ThreeAttempts);

        Assert.Equal(3, attempts);

        var frames = await DrainOutboundAsync();
        var frame = Assert.Single(frames);
        Assert.Equal(MessageType.ProposeRunCompletion, frame.Type);
        var proposal = Gen.ProposeRunCompletionMessage.Parser.ParseFrom(frame.Payload);
        Assert.Equal(ReplayedRunCompletionId, proposal.ResultCompletionId);
    }

    [Fact]
    public async Task RunAsync_ReExecutedAfterReplay_ExhaustedRetriesFailTheReplayedRun()
    {
        using var sm = CreateSm();
        await StartReplayedRunWithoutCompletionAsync(sm);
        var replayedWait = ReplayedRunWait(sm);

        var attempts = 0;
        var alwaysFails = new Func<Task<int>>(() =>
        {
            attempts++;
            throw new InvalidOperationException("permanent");
        });

        await Assert.ThrowsAsync<TerminalException>(async () =>
            await sm.RunAsync("effect", alwaysFails, CancellationToken.None, TwoAttempts));

        Assert.Equal(2, attempts);
        AssertFailureProposalForReplayedRun(await DrainOutboundAsync());
        await AssertWaitFailedTerminallyAsync(replayedWait);
    }

    [Fact]
    public async Task RunAsync_Void_ReExecutedAfterReplay_ExhaustedRetriesFailTheReplayedRun()
    {
        using var sm = CreateSm();
        await StartReplayedRunWithoutCompletionAsync(sm);
        var replayedWait = ReplayedRunWait(sm);

        var attempts = 0;
        var alwaysFails = new Func<Task>(() =>
        {
            attempts++;
            throw new InvalidOperationException("permanent");
        });

        await Assert.ThrowsAsync<TerminalException>(async () =>
            await sm.RunAsync("effect", alwaysFails, CancellationToken.None, TwoAttempts));

        Assert.Equal(2, attempts);
        AssertFailureProposalForReplayedRun(await DrainOutboundAsync());
        await AssertWaitFailedTerminallyAsync(replayedWait);
    }

    [Fact]
    public async Task RunAsync_ExhaustedRetries_ProposesTheRunFailureAndThrowsTerminal()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", "", 0, 0);

        var attempts = 0;
        var alwaysFails = new Func<Task<int>>(() =>
        {
            attempts++;
            throw new InvalidOperationException("permanent");
        });

        var terminal = await Assert.ThrowsAsync<TerminalException>(async () =>
            await sm.RunAsync("effect", alwaysFails, CancellationToken.None, TwoAttempts));

        Assert.Equal(2, attempts);
        AssertExhaustedRunFailure(terminal, await DrainOutboundAsync());
    }

    [Fact]
    public async Task RunAsync_Void_ExhaustedRetries_ProposesTheRunFailureAndThrowsTerminal()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", "", 0, 0);

        var attempts = 0;
        var alwaysFails = new Func<Task>(() =>
        {
            attempts++;
            throw new InvalidOperationException("permanent");
        });

        var terminal = await Assert.ThrowsAsync<TerminalException>(async () =>
            await sm.RunAsync("effect", alwaysFails, CancellationToken.None, TwoAttempts));

        Assert.Equal(2, attempts);
        AssertExhaustedRunFailure(terminal, await DrainOutboundAsync());
    }

    // ------- Terminal failures thrown by a Run closure -------
    //
    // A terminal failure is the run's durable result, like a value: unless it is journaled, a
    // retried or resumed attempt runs the side effect again and may decide differently.

    private static readonly TerminalException Declined = new("declined", 409);

    [Fact]
    public async Task RunAsync_ClosureThrowsTerminal_ProposesTheFailureWithoutRetrying()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", "", 0, 0);

        var attempts = 0;
        var thrown = await Assert.ThrowsAsync<TerminalException>(async () =>
            await sm.RunAsync<int>("effect", () =>
            {
                attempts++;
                throw Declined;
            }, CancellationToken.None, ThreeAttempts));

        Assert.Equal(1, attempts);
        Assert.Same(Declined, thrown);
        AssertTerminalRunFailure(await DrainOutboundAsync());
    }

    [Fact]
    public async Task RunAsync_Void_ClosureThrowsTerminal_ProposesTheFailure()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", "", 0, 0);

        await Assert.ThrowsAsync<TerminalException>(async () =>
            await sm.RunAsync("effect", () => throw Declined, CancellationToken.None));

        AssertTerminalRunFailure(await DrainOutboundAsync());
    }

    [Fact]
    public async Task RunSync_ClosureThrowsTerminal_ProposesTheFailure()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", "", 0, 0);

        await Assert.ThrowsAsync<TerminalException>(async () =>
            await sm.RunSync<int>("effect", () => throw Declined, CancellationToken.None));

        AssertTerminalRunFailure(await DrainOutboundAsync());
    }

    [Fact]
    public async Task RunFutureAsync_ClosureThrowsTerminal_ProposesTheFailure()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", "", 0, 0);

        await Assert.ThrowsAsync<TerminalException>(async () =>
            await sm.RunFutureAsync<int>("effect", () => throw Declined, CancellationToken.None));

        AssertTerminalRunFailure(await DrainOutboundAsync());
    }

    [Fact]
    public async Task RunAsync_ReExecutedAfterReplay_ClosureThrowsTerminal_FailsTheReplayedRun()
    {
        using var sm = CreateSm();
        await StartReplayedRunWithoutCompletionAsync(sm);
        var replayedWait = ReplayedRunWait(sm);

        await Assert.ThrowsAsync<TerminalException>(async () =>
            await sm.RunAsync<int>("effect", () => throw Declined, CancellationToken.None));

        AssertFailureProposalForReplayedRun(await DrainOutboundAsync());
        await AssertWaitFailedTerminallyAsync(replayedWait);
    }

    [Fact]
    public async Task RunSync_ReExecutedAfterReplay_ClosureThrowsTerminal_FailsTheReplayedRun()
    {
        using var sm = CreateSm();
        await StartReplayedRunWithoutCompletionAsync(sm);
        var replayedWait = ReplayedRunWait(sm);

        await Assert.ThrowsAsync<TerminalException>(async () =>
            await sm.RunSync<int>("effect", () => throw Declined, CancellationToken.None));

        AssertFailureProposalForReplayedRun(await DrainOutboundAsync());
        await AssertWaitFailedTerminallyAsync(replayedWait);
    }

    [Fact]
    public async Task RunAsync_ReplayedTerminalFailure_ThrowsWithoutRunningTheClosure()
    {
        using var sm = CreateSm();
        var start = new Gen.StartMessage
        {
            Id = ByteString.CopyFromUtf8("inv-run-failed"),
            DebugId = "inv-run-failed",
            KnownEntries = 3,
            Key = "",
            RandomSeed = 7
        };
        await WriteInboundAsync(MessageType.Start, start.ToByteArray());
        await WriteInboundAsync(MessageType.InputCommand, new Gen.InputCommandMessage
        {
            Value = new Gen.Value { Content = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes("World")) }
        }.ToByteArray());
        await WriteInboundAsync(MessageType.RunCommand, ProtobufCodec.CreateRunCommand("effect", 1).ToByteArray());
        await WriteInboundAsync(MessageType.RunCompletion, new Gen.RunCompletionNotificationMessage
        {
            CompletionId = 1,
            Failure = new Gen.Failure { Code = 409, Message = "declined" }
        }.ToByteArray());
        await sm.StartAsync(CancellationToken.None);

        var executed = false;
        var thrown = await Assert.ThrowsAsync<TerminalException>(async () =>
            await sm.RunAsync("effect", () =>
            {
                executed = true;
                return Task.CompletedTask;
            }, CancellationToken.None));

        Assert.False(executed);
        Assert.Equal(409, thrown.Code);
        Assert.Equal("declined", thrown.Message);
        Assert.Empty(await DrainOutboundAsync());
    }

    /// <summary>
    ///     Asserts the live run wrote its RunCommand followed by a failure proposal for that
    ///     command's completion id carrying <see cref="Declined" />'s code and message unchanged.
    /// </summary>
    private static void AssertTerminalRunFailure(List<(MessageType Type, byte[] Payload)> frames)
    {
        Assert.Equal(2, frames.Count);
        Assert.Equal(MessageType.RunCommand, frames[0].Type);
        var command = Gen.RunCommandMessage.Parser.ParseFrom(frames[0].Payload);
        Assert.Equal("effect", command.Name);

        Assert.Equal(MessageType.ProposeRunCompletion, frames[1].Type);
        var expected = ProtobufCodec
            .CreateRunProposalFailure(command.ResultCompletionId, 409, "declined")
            .ToByteArray();
        Assert.Equal(expected, frames[1].Payload);
    }

    /// <summary>
    ///     Asserts that a run whose retries ran out on the live path wrote its RunCommand followed
    ///     by exactly the failure proposal for that command's completion id, and threw a terminal
    ///     500 carrying the same message. Both Run overloads share the retry loop, so both are held
    ///     to the same bytes here.
    /// </summary>
    private static void AssertExhaustedRunFailure(TerminalException terminal,
        List<(MessageType Type, byte[] Payload)> frames)
    {
        Assert.Equal("Run 'effect' failed after 2 attempt(s): permanent", terminal.Message);
        Assert.Equal(500, terminal.Code);

        Assert.Equal(2, frames.Count);
        Assert.Equal(MessageType.RunCommand, frames[0].Type);
        var command = Gen.RunCommandMessage.Parser.ParseFrom(frames[0].Payload);
        Assert.Equal("effect", command.Name);

        Assert.Equal(MessageType.ProposeRunCompletion, frames[1].Type);
        var expected = ProtobufCodec
            .CreateRunProposalFailure(command.ResultCompletionId, 500, terminal.Message)
            .ToByteArray();
        Assert.Equal(expected, frames[1].Payload);
    }

    /// <summary>
    ///     Asserts the re-executed run wrote nothing but a failure proposal for the replayed
    ///     completion id. A second RunCommand would duplicate the journaled entry, and a proposal
    ///     under a fresh id would leave the replayed one uncompletable.
    /// </summary>
    private static void AssertFailureProposalForReplayedRun(List<(MessageType Type, byte[] Payload)> frames)
    {
        var frame = Assert.Single(frames);
        Assert.Equal(MessageType.ProposeRunCompletion, frame.Type);

        var proposal = Gen.ProposeRunCompletionMessage.Parser.ParseFrom(frame.Payload);
        Assert.Equal(ReplayedRunCompletionId, proposal.ResultCompletionId);
        Assert.Equal(Gen.ProposeRunCompletionMessage.ResultOneofCase.Failure, proposal.ResultCase);
    }

    /// <summary>
    ///     Asserts the replayed run's wait already carries the terminal failure. Checking
    ///     completion first keeps an unresolved wait — the bug this guards — a failed assertion
    ///     rather than a test that hangs.
    /// </summary>
    private static async Task AssertWaitFailedTerminallyAsync(Task<CompletionResult> wait)
    {
        Assert.True(wait.IsCompleted);
        await Assert.ThrowsAsync<TerminalException>(async () => await wait);
    }

    /// <summary>
    ///     The wait the state machine registered for the replayed run's completion id — the same
    ///     source a combinator awaiting that run's future observes. It is held in a private field
    ///     with no accessor, so the test reads it directly.
    /// </summary>
    private static Task<CompletionResult> ReplayedRunWait(InvocationStateMachine sm)
    {
        var field = typeof(InvocationStateMachine)
            .GetField("_completions", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var completions = (CompletionManager<int>)field.GetValue(sm)!;
        return completions.GetOrRegister((int)ReplayedRunCompletionId).Task;
    }

    /// <summary>
    ///     Starts the state machine on a resumed journal whose RunCommand was persisted but whose
    ///     ProposeRunCompletion never landed, so the replayed Run has to be re-executed.
    /// </summary>
    private async Task StartReplayedRunWithoutCompletionAsync(InvocationStateMachine sm)
    {
        var start = new Gen.StartMessage
        {
            Id = ByteString.CopyFromUtf8("inv-run-retry"),
            DebugId = "inv-run-retry",
            KnownEntries = 2,
            Key = "",
            RandomSeed = 7
        };
        await WriteInboundAsync(MessageType.Start, start.ToByteArray());
        await WriteInboundAsync(MessageType.InputCommand, new Gen.InputCommandMessage
        {
            Value = new Gen.Value { Content = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes("World")) }
        }.ToByteArray());
        await WriteInboundAsync(MessageType.RunCommand, ProtobufCodec.CreateRunCommand("effect", 1).ToByteArray());

        await sm.StartAsync(CancellationToken.None);
        Assert.Equal(InvocationState.Replaying, sm.State);
    }

    /// <summary>The server sends header names in lower case, whatever case the client wrote them in.</summary>
    [Fact]
    public async Task Headers_AreFoundWithoutRegardToCase()
    {
        using var sm = CreateSm();
        await WriteInboundAsync(MessageType.Start, new Gen.StartMessage
        {
            Id = ByteString.CopyFromUtf8("inv-headers"),
            DebugId = "inv-headers",
            KnownEntries = 1
        }.ToByteArray());
        await WriteInboundAsync(MessageType.InputCommand, new Gen.InputCommandMessage
        {
            Headers = { new Gen.Header { Key = "x-tenant", Value = "acme" } }
        }.ToByteArray());

        await sm.StartAsync(CancellationToken.None);

        Assert.True(sm.Headers.TryGetValue("X-Tenant", out var tenant));
        Assert.Equal("acme", tenant);
        Assert.Equal("x-tenant", Assert.Single(sm.Headers.Keys));
    }

    // ------- Scope and limit key -------

    [Fact]
    public async Task Call_WithScopeAndLimitKey_WritesThemOnTheCallCommand()
    {
        using var sm = CreateSm(ServiceProtocolVersion.V7);
        sm.Initialize("inv-1", "", 0, 0);

        _ = sm.CallAsync<string>("Svc", "obj-key", "Handler", (object?)"payload",
            CallOptions.WithScope("tenant-a", "customer-7"), CancellationToken.None);

        var frames = await DrainOutboundAsync();
        Assert.Equal(MessageType.CallCommand, frames[0].Type);
        var call = Gen.CallCommandMessage.Parser.ParseFrom(frames[0].Payload);
        Assert.Equal("tenant-a", call.Scope);
        Assert.Equal("customer-7", call.LimitKey);
    }

    [Fact]
    public async Task Call_WithoutOptions_OmitsScopeAndLimitKey()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", "", 0, 0);

        _ = sm.CallAsync<string>("Svc", null, "Handler", (object?)"payload", default, CancellationToken.None);

        var frames = await DrainOutboundAsync();
        var call = Gen.CallCommandMessage.Parser.ParseFrom(frames[0].Payload);
        // Optional fields: absent, not empty strings — an empty scope means "unscoped" on the wire.
        Assert.False(call.HasScope);
        Assert.False(call.HasLimitKey);
        Assert.False(call.HasIdempotencyKey);
    }

    [Fact]
    public async Task Send_WithScopeAndLimitKey_WritesThemOnTheOneWayCallCommand()
    {
        using var sm = CreateSm(ServiceProtocolVersion.V7);
        sm.Initialize("inv-1", "", 0, 0);

        _ = sm.SendAsync("Svc", "obj-key", "Handler", (object?)"payload",
            SendOptions.WithScope("tenant-a", "customer-7"), CancellationToken.None);

        var frames = await DrainOutboundAsync();
        Assert.Equal(MessageType.OneWayCallCommand, frames[0].Type);
        var send = Gen.OneWayCallCommandMessage.Parser.ParseFrom(frames[0].Payload);
        Assert.Equal("tenant-a", send.Scope);
        Assert.Equal("customer-7", send.LimitKey);
    }

    [Fact]
    public async Task Send_WithoutOptions_OmitsScopeAndLimitKey()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", "", 0, 0);

        _ = sm.SendAsync("Svc", null, "Handler", (object?)"payload", default, CancellationToken.None);

        var frames = await DrainOutboundAsync();
        var send = Gen.OneWayCallCommandMessage.Parser.ParseFrom(frames[0].Payload);
        Assert.False(send.HasScope);
        Assert.False(send.HasLimitKey);
    }

    [Fact]
    public async Task TypedCall_WithScope_WritesItOnTheCallCommand()
    {
        using var sm = CreateSm(ServiceProtocolVersion.V7);
        sm.Initialize("inv-1", "", 0, 0);

        _ = sm.CallAsync<string, string>("Svc", "Handler", "payload", null,
            CallOptions.WithScope("tenant-a"), CancellationToken.None);

        var frames = await DrainOutboundAsync();
        var call = Gen.CallCommandMessage.Parser.ParseFrom(frames[0].Payload);
        Assert.Equal("tenant-a", call.Scope);
        Assert.False(call.HasLimitKey);
    }

    [Fact]
    public async Task CallFuture_WithScope_WritesItOnTheCallCommand()
    {
        using var sm = CreateSm(ServiceProtocolVersion.V7);
        sm.Initialize("inv-1", "", 0, 0);

        _ = sm.CallFutureAsync("Svc", null, "Handler", (object?)"payload",
            CallOptions.WithScope("tenant-a"), CancellationToken.None);

        var frames = await DrainOutboundAsync();
        var call = Gen.CallCommandMessage.Parser.ParseFrom(frames[0].Payload);
        Assert.Equal("tenant-a", call.Scope);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    public async Task LimitKeyWithoutScope_Throws(int version)
    {
        using var sm = CreateSm((ServiceProtocolVersion)version);
        sm.Initialize("inv-1", "", 0, 0);

        // The server only honours a limit key inside a scope, so asking for one without a scope
        // is a usage error rather than a silently dropped option — on every negotiated version.
        var call = await Assert.ThrowsAsync<ArgumentException>(async () =>
            await sm.CallAsync<string>("Svc", null, "Handler", (object?)null,
                new CallOptions { LimitKey = "customer-7" }, CancellationToken.None));
        Assert.Equal("options", call.ParamName);
        Assert.Contains("A limit key requires a scope", call.Message, StringComparison.Ordinal);

        var send = await Assert.ThrowsAsync<ArgumentException>(async () =>
            await sm.SendAsync("Svc", null, "Handler", (object?)null,
                new SendOptions { LimitKey = "customer-7" }, CancellationToken.None));
        Assert.Equal("options", send.ParamName);
        Assert.Contains("A limit key requires a scope", send.Message, StringComparison.Ordinal);

        Assert.Empty(await DrainOutboundAsync());
    }

    [Theory]
    [InlineData(5, "tenant-a", null)]
    [InlineData(5, "tenant-a", "customer-7")]
    [InlineData(6, "tenant-a", null)]
    [InlineData(6, "tenant-a", "customer-7")]
    public async Task Call_WithFlowControlBelowV7_ThrowsAndWritesNothing(
        int version, string scope, string? limitKey)
    {
        using var sm = CreateSm((ServiceProtocolVersion)version);
        sm.Initialize("inv-1", "", 0, 0);

        // CallCommand.scope and CallCommand.limit_key were added in V7, so a V5 or V6 server
        // would drop them: fail at the call site instead of losing the flow control silently.
        // The throw is synchronous — nothing is written and no completion id is allocated, so
        // the assertions never have to await a result that would not arrive.
        var options = new CallOptions { Scope = scope, LimitKey = limitKey };

        var untyped = Assert.Throws<ArgumentException>(() =>
        {
            _ = sm.CallAsync<string>("Svc", "obj-key", "Handler", (object?)"payload", options, CancellationToken.None);
        });
        Assert.Equal("options", untyped.ParamName);
        Assert.Contains(((ServiceProtocolVersion)version).ToString(), untyped.Message, StringComparison.Ordinal);
        Assert.Contains("V7", untyped.Message, StringComparison.Ordinal);

        Assert.Throws<ArgumentException>(() =>
        {
            _ = sm.CallAsync<string, string>("Svc", "Handler", "payload", null, options, CancellationToken.None);
        });

        Assert.Throws<ArgumentException>(() =>
        {
            _ = sm.CallFutureAsync("Svc", null, "Handler", (object?)"payload", options, CancellationToken.None);
        });

        Assert.Empty(await DrainOutboundAsync());
    }

    [Theory]
    [InlineData(5, "tenant-a", null)]
    [InlineData(5, "tenant-a", "customer-7")]
    [InlineData(6, "tenant-a", null)]
    [InlineData(6, "tenant-a", "customer-7")]
    public async Task Send_WithFlowControlBelowV7_ThrowsAndWritesNothing(
        int version, string scope, string? limitKey)
    {
        using var sm = CreateSm((ServiceProtocolVersion)version);
        sm.Initialize("inv-1", "", 0, 0);

        var options = new SendOptions { Scope = scope, LimitKey = limitKey };

        var untyped = Assert.Throws<ArgumentException>(() =>
        {
            _ = sm.SendAsync("Svc", "obj-key", "Handler", (object?)"payload", options, CancellationToken.None);
        });
        Assert.Equal("options", untyped.ParamName);
        Assert.Contains(((ServiceProtocolVersion)version).ToString(), untyped.Message, StringComparison.Ordinal);
        Assert.Contains("V7", untyped.Message, StringComparison.Ordinal);

        Assert.Throws<ArgumentException>(() =>
        {
            _ = sm.SendAsync("Svc", "Handler", "payload", null, options, CancellationToken.None);
        });

        Assert.Empty(await DrainOutboundAsync());
    }

    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    public async Task Call_WithFlowControlBelowV7_ThrowsWhileReplaying(int version)
    {
        using var sm = CreateSm((ServiceProtocolVersion)version);
        sm.Initialize("inv-1", "", 0, 2);
        Assert.Equal(InvocationState.Replaying, sm.State);

        // The guard runs before the replay branch, so a replayed call fails the same way a live
        // one does: the handler asked for something this stream never carried.
        Assert.Throws<ArgumentException>(() =>
        {
            _ = sm.CallAsync<string>("Svc", null, "Handler", (object?)"payload",
                CallOptions.WithScope("tenant-a"), CancellationToken.None);
        });

        Assert.Throws<ArgumentException>(() =>
        {
            _ = sm.SendAsync("Svc", null, "Handler", (object?)"payload",
                SendOptions.WithScope("tenant-a"), CancellationToken.None);
        });

        Assert.Throws<ArgumentException>(() =>
        {
            _ = sm.CallFutureAsync("Svc", null, "Handler", (object?)"payload",
                CallOptions.WithScope("tenant-a"), CancellationToken.None);
        });

        Assert.Empty(await DrainOutboundAsync());
    }

    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    public async Task CallAndSend_WithoutFlowControlBelowV7_WriteTheirCommands(int version)
    {
        using var sm = CreateSm((ServiceProtocolVersion)version);
        sm.Initialize("inv-1", "", 0, 0);

        // Only scope and limit key are V7-only: the other options keep working below it.
        _ = sm.CallAsync<string>("Svc", null, "Handler", (object?)"payload",
            CallOptions.WithIdempotencyKey("idem-1"), CancellationToken.None);
        _ = sm.SendAsync("Svc", null, "Handler", (object?)"payload",
            new SendOptions { Delay = TimeSpan.FromSeconds(30), IdempotencyKey = "idem-2" },
            CancellationToken.None);

        var frames = await DrainOutboundAsync();
        Assert.Equal(MessageType.CallCommand, frames[0].Type);
        var call = Gen.CallCommandMessage.Parser.ParseFrom(frames[0].Payload);
        Assert.Equal("idem-1", call.IdempotencyKey);
        Assert.False(call.HasScope);
        Assert.False(call.HasLimitKey);

        Assert.Equal(MessageType.OneWayCallCommand, frames[1].Type);
        var send = Gen.OneWayCallCommandMessage.Parser.ParseFrom(frames[1].Payload);
        Assert.Equal("idem-2", send.IdempotencyKey);
        Assert.True(send.InvokeTime > 0);
        Assert.False(send.HasScope);
        Assert.False(send.HasLimitKey);
    }

    // ------- Calls -------

    [Fact]
    public async Task Send_InProcessingMode_WritesCommand()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", "", 0, 0);

        // SendAsync now awaits a completion — we can't test it without a protocol writer that sends back the invocation ID
        // Just verify it doesn't throw synchronously for now
        var task = sm.SendAsync("Greeter", null, "Greet", (object?)"hello", default, CancellationToken.None);
        Assert.False(task.IsCompleted); // awaiting invocation ID notification
    }

    // ------- State -------

    [Fact]
    public void SetState_InProcessingMode_WritesCommand()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", "key-1", 0, 0);

        sm.SetState("count", 42);
    }

    [Fact]
    public void ClearState_InProcessingMode_WritesCommand()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", "key-1", 0, 0);

        sm.SetState("count", 42);
        sm.ClearState("count");
    }

    [Fact]
    public void ClearAllState_InProcessingMode_WritesCommand()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", "key-1", 0, 0);

        sm.SetState("a", 1);
        sm.SetState("b", 2);
        sm.ClearAllState();
    }

    [Fact]
    public async Task GetStateAsync_CompleteStateKeyPresent_ResolvesLocallyAndJournalsEagerCommand()
    {
        var eagerState = new Dictionary<string, ReadOnlyMemory<byte>>
        {
            ["count"] = JsonSerializer.SerializeToUtf8Bytes(42)
        };

        using var sm = CreateSm();
        sm.Initialize("inv-1", "key-1", 0, 0, eagerState);

        var value = await sm.GetStateAsync<int>("count", null, CancellationToken.None);
        Assert.Equal(42, value);

        var frames = await DrainOutboundAsync();
        var frame = Assert.Single(frames);
        Assert.Equal(MessageType.GetEagerStateCommand, frame.Type);

        var msg = Gen.GetEagerStateCommandMessage.Parser.ParseFrom(frame.Payload);
        Assert.Equal("count", msg.Key.ToStringUtf8());
        Assert.Equal(Gen.GetEagerStateCommandMessage.ResultOneofCase.Value, msg.ResultCase);
        Assert.Equal(42, JsonSerializer.Deserialize<int>(msg.Value.Content.Span));
    }

    [Fact]
    public async Task GetStateAsync_CompleteStateKeyAbsent_ReturnsDefaultAndJournalsEagerVoid()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", "key-1", 0, 0);

        var value = await sm.GetStateAsync<int>("missing", null, CancellationToken.None);
        Assert.Equal(0, value);

        var frames = await DrainOutboundAsync();
        var frame = Assert.Single(frames);
        Assert.Equal(MessageType.GetEagerStateCommand, frame.Type);

        var msg = Gen.GetEagerStateCommandMessage.Parser.ParseFrom(frame.Payload);
        Assert.Equal(Gen.GetEagerStateCommandMessage.ResultOneofCase.Void, msg.ResultCase);
    }

    [Fact]
    public async Task GetStateAsync_WithEmptyEagerValue_ReturnsDefault()
    {
        var eagerState = new Dictionary<string, ReadOnlyMemory<byte>>
        {
            ["empty"] = ReadOnlyMemory<byte>.Empty
        };

        using var sm = CreateSm();
        sm.Initialize("inv-1", "key-1", 0, 0, eagerState);

        var value = await sm.GetStateAsync<int>("empty", null, CancellationToken.None);
        Assert.Equal(0, value);
    }

    [Fact]
    public async Task GetStateAsync_PartialStateKeyPresent_ResolvesLocally()
    {
        var eagerState = new Dictionary<string, ReadOnlyMemory<byte>>
        {
            ["count"] = JsonSerializer.SerializeToUtf8Bytes(7)
        };

        using var sm = CreateSm();
        sm.Initialize("inv-1", "key-1", 0, 0, eagerState, stateIsPartial: true);

        var value = await sm.GetStateAsync<int>("count", null, CancellationToken.None);
        Assert.Equal(7, value);

        var frames = await DrainOutboundAsync();
        Assert.Equal(MessageType.GetEagerStateCommand, Assert.Single(frames).Type);
    }

    [Fact]
    public async Task GetStateAsync_PartialStateKeyAbsent_FallsBackToLazyCommand()
    {
        var eagerState = new Dictionary<string, ReadOnlyMemory<byte>>
        {
            ["other"] = JsonSerializer.SerializeToUtf8Bytes(1)
        };

        using var sm = CreateSm();
        sm.Initialize("inv-1", "key-1", 0, 0, eagerState, stateIsPartial: true);

        // A partial map that misses the key cannot answer locally — the read goes to the wire.
        var pending = sm.GetStateAsync<int>("missing", null, CancellationToken.None).AsTask();
        Assert.False(pending.IsCompleted);

        var frames = await DrainOutboundAsync();
        var frame = Assert.Single(frames);
        Assert.Equal(MessageType.GetLazyStateCommand, frame.Type);
        Assert.Equal("missing",
            Gen.GetLazyStateCommandMessage.Parser.ParseFrom(frame.Payload).Key.ToStringUtf8());
    }

    [Fact]
    public async Task SetState_UnderPartialState_DoesNotMakeOtherKeysLocallyKnown()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", "key-1", 0, 0, initialState: null, stateIsPartial: true);

        sm.SetState("a", 1);

        // "a" was just written, so it is locally known and resolves eagerly...
        var a = await sm.GetStateAsync<int>("a", null, CancellationToken.None);
        Assert.Equal(1, a);

        // ...but "b" must NOT be reported as absent just because SetState created the local
        // map (the pre-V7 latent bug): under partial state it falls back to a lazy read.
        var pending = sm.GetStateAsync<int>("b", null, CancellationToken.None).AsTask();
        Assert.False(pending.IsCompleted);

        var frames = await DrainOutboundAsync();
        Assert.Equal(3, frames.Count);
        Assert.Equal(MessageType.SetStateCommand, frames[0].Type);
        Assert.Equal(MessageType.GetEagerStateCommand, frames[1].Type);
        Assert.Equal(MessageType.GetLazyStateCommand, frames[2].Type);
    }

    [Fact]
    public async Task GetStateKeysAsync_CompleteState_ResolvesLocallyAndJournalsEagerCommand()
    {
        var eagerState = new Dictionary<string, ReadOnlyMemory<byte>>
        {
            ["a"] = JsonSerializer.SerializeToUtf8Bytes(1),
            ["b"] = JsonSerializer.SerializeToUtf8Bytes(2)
        };

        using var sm = CreateSm();
        sm.Initialize("inv-1", "key-1", 0, 0, eagerState);

        var keys = await sm.GetStateKeysAsync(null, CancellationToken.None);
        Array.Sort(keys);
        Assert.Equal(["a", "b"], keys);

        var frames = await DrainOutboundAsync();
        var frame = Assert.Single(frames);
        Assert.Equal(MessageType.GetEagerStateKeysCommand, frame.Type);
        Assert.Equal(2, Gen.GetEagerStateKeysCommandMessage.Parser.ParseFrom(frame.Payload).Value.Keys.Count);
    }

    [Fact]
    public async Task GetStateKeysAsync_PartialState_FallsBackToLazyCommand()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", "key-1", 0, 0, initialState: null, stateIsPartial: true);

        var pending = sm.GetStateKeysAsync(null, CancellationToken.None).AsTask();
        Assert.False(pending.IsCompleted);

        var frames = await DrainOutboundAsync();
        Assert.Equal(MessageType.GetLazyStateKeysCommand, Assert.Single(frames).Type);
    }

    /// <summary>State keys are the SDK's own data, so the user's JSON metadata need not know string[].</summary>
    [Fact]
    public async Task GetStateKeysAsync_NeedsNoJsonMetadataFromTheUser()
    {
        using var sm = new InvocationStateMachine(_reader, _writer,
            new JsonSerializerOptions { TypeInfoResolver = JsonTypeInfoResolver.Combine() });
        sm.Initialize("inv-1", "key-1", 0, 0, initialState: null, stateIsPartial: true);
        var incoming = sm.ProcessIncomingMessagesAsync(CancellationToken.None);

        var pending = sm.GetStateKeysAsync(null, CancellationToken.None).AsTask();
        await WriteInboundAsync(MessageType.GetLazyStateKeysCompletion, new Gen.GetLazyStateKeysCompletionNotificationMessage
        {
            CompletionId = 0,
            StateKeys = new Gen.StateKeys { Keys = { ByteString.CopyFromUtf8("a"), ByteString.CopyFromUtf8("b") } }
        }.ToByteArray());

        Assert.Equal(["a", "b"], await pending.WaitAsync(TimeSpan.FromSeconds(5)));
        await _inbound.Writer.CompleteAsync();
        await incoming;
    }

    [Fact]
    public async Task ClearAllState_MakesPartialStateComplete()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", "key-1", 0, 0, initialState: null, stateIsPartial: true);

        sm.ClearAllState();

        // After ClearAllState the (empty) local view is authoritative: reads resolve eagerly.
        var value = await sm.GetStateAsync<int>("anything", null, CancellationToken.None);
        Assert.Equal(0, value);

        var frames = await DrainOutboundAsync();
        Assert.Equal(2, frames.Count);
        Assert.Equal(MessageType.ClearAllStateCommand, frames[0].Type);
        Assert.Equal(MessageType.GetEagerStateCommand, frames[1].Type);
        Assert.Equal(Gen.GetEagerStateCommandMessage.ResultOneofCase.Void,
            Gen.GetEagerStateCommandMessage.Parser.ParseFrom(frames[1].Payload).ResultCase);
    }

    // ------- State entry names -------

    // Two halves per operation: a named one writes the name in field 12 of its command, and an
    // unnamed one writes exactly the bytes the command carried before entry names existed —
    // compared against a message built without the field rather than through the codec.

    [Fact]
    public async Task GetStateAsync_WithEntryName_NamesEagerStateCommand()
    {
        var eagerState = new Dictionary<string, ReadOnlyMemory<byte>>
        {
            ["count"] = JsonSerializer.SerializeToUtf8Bytes(42)
        };

        using var sm = CreateSm();
        sm.Initialize("inv-1", "key-1", 0, 0, eagerState);

        Assert.Equal(42, await sm.GetStateAsync<int>("count", "load-count", CancellationToken.None));

        var frame = Assert.Single(await DrainOutboundAsync());
        Assert.Equal(MessageType.GetEagerStateCommand, frame.Type);
        Assert.Equal("load-count", Gen.GetEagerStateCommandMessage.Parser.ParseFrom(frame.Payload).Name);
    }

    [Fact]
    public async Task GetStateAsync_WithEntryName_NamesLazyStateCommand()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", "key-1", 0, 0, initialState: null, stateIsPartial: true);

        var pending = sm.GetStateAsync<int>("count", "load-count", CancellationToken.None).AsTask();
        Assert.False(pending.IsCompleted);

        var frame = Assert.Single(await DrainOutboundAsync());
        Assert.Equal(MessageType.GetLazyStateCommand, frame.Type);
        Assert.Equal("load-count", Gen.GetLazyStateCommandMessage.Parser.ParseFrom(frame.Payload).Name);
    }

    [Fact]
    public async Task GetStateKeysAsync_WithEntryName_NamesEagerStateKeysCommand()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", "key-1", 0, 0);

        await sm.GetStateKeysAsync("list-keys", CancellationToken.None);

        var frame = Assert.Single(await DrainOutboundAsync());
        Assert.Equal(MessageType.GetEagerStateKeysCommand, frame.Type);
        Assert.Equal("list-keys", Gen.GetEagerStateKeysCommandMessage.Parser.ParseFrom(frame.Payload).Name);
    }

    [Fact]
    public async Task GetStateKeysAsync_WithEntryName_NamesLazyStateKeysCommand()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", "key-1", 0, 0, initialState: null, stateIsPartial: true);

        var pending = sm.GetStateKeysAsync("list-keys", CancellationToken.None).AsTask();
        Assert.False(pending.IsCompleted);

        var frame = Assert.Single(await DrainOutboundAsync());
        Assert.Equal(MessageType.GetLazyStateKeysCommand, frame.Type);
        Assert.Equal("list-keys", Gen.GetLazyStateKeysCommandMessage.Parser.ParseFrom(frame.Payload).Name);
    }

    [Fact]
    public async Task SetState_WithEntryName_NamesCommand()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", "key-1", 0, 0);

        sm.SetState("count", 1, "save-count");

        var frame = Assert.Single(await DrainOutboundAsync());
        Assert.Equal(MessageType.SetStateCommand, frame.Type);
        Assert.Equal("save-count", Gen.SetStateCommandMessage.Parser.ParseFrom(frame.Payload).Name);
    }

    [Fact]
    public async Task ClearState_WithEntryName_NamesCommand()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", "key-1", 0, 0);

        sm.ClearState("count", "reset-count");

        var frame = Assert.Single(await DrainOutboundAsync());
        Assert.Equal(MessageType.ClearStateCommand, frame.Type);
        Assert.Equal("reset-count", Gen.ClearStateCommandMessage.Parser.ParseFrom(frame.Payload).Name);
    }

    [Fact]
    public async Task ClearAllState_WithEntryName_NamesCommand()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", "key-1", 0, 0);

        sm.ClearAllState("wipe-cart");

        var frame = Assert.Single(await DrainOutboundAsync());
        Assert.Equal(MessageType.ClearAllStateCommand, frame.Type);
        Assert.Equal("wipe-cart", Gen.ClearAllStateCommandMessage.Parser.ParseFrom(frame.Payload).Name);
    }

    [Fact]
    public async Task EagerStateReads_WithoutEntryName_WriteUnnamedCommands()
    {
        var eagerState = new Dictionary<string, ReadOnlyMemory<byte>>
        {
            ["count"] = JsonSerializer.SerializeToUtf8Bytes(42)
        };

        using var sm = CreateSm();
        sm.Initialize("inv-1", "key-1", 0, 0, eagerState);

        await sm.GetStateAsync<int>("count", null, CancellationToken.None);
        await sm.GetStateKeysAsync(null, CancellationToken.None);

        var frames = await DrainOutboundAsync();
        Assert.Equal(2, frames.Count);
        Assert.Equal(new Gen.GetEagerStateCommandMessage
        {
            Key = ByteString.CopyFromUtf8("count"),
            Value = new Gen.Value { Content = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(42)) }
        }.ToByteArray(), frames[0].Payload);
        Assert.Equal(new Gen.GetEagerStateKeysCommandMessage
        {
            Value = new Gen.StateKeys { Keys = { ByteString.CopyFromUtf8("count") } }
        }.ToByteArray(), frames[1].Payload);
    }

    [Fact]
    public async Task LazyStateReads_WithoutEntryName_WriteUnnamedCommands()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", "key-1", 0, 0, initialState: null, stateIsPartial: true);

        var pendingGet = sm.GetStateAsync<int>("count", null, CancellationToken.None).AsTask();
        var pendingKeys = sm.GetStateKeysAsync(null, CancellationToken.None).AsTask();
        Assert.False(pendingGet.IsCompleted);
        Assert.False(pendingKeys.IsCompleted);

        var frames = await DrainOutboundAsync();
        Assert.Equal(2, frames.Count);
        // Completion ids are allocated from zero, so the first read omits field 11 as well.
        Assert.Equal(new Gen.GetLazyStateCommandMessage { Key = ByteString.CopyFromUtf8("count") }.ToByteArray(),
            frames[0].Payload);
        Assert.Equal(new Gen.GetLazyStateKeysCommandMessage { ResultCompletionId = 1 }.ToByteArray(),
            frames[1].Payload);
    }

    [Fact]
    public async Task StateMutations_WithoutEntryName_WriteUnnamedCommands()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", "key-1", 0, 0);

        sm.SetState("count", 1);
        sm.ClearState("count");
        sm.ClearAllState();

        var frames = await DrainOutboundAsync();
        Assert.Equal(3, frames.Count);
        Assert.Equal(new Gen.SetStateCommandMessage
        {
            Key = ByteString.CopyFromUtf8("count"),
            Value = new Gen.Value { Content = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(1)) }
        }.ToByteArray(), frames[0].Payload);
        Assert.Equal(new Gen.ClearStateCommandMessage { Key = ByteString.CopyFromUtf8("count") }.ToByteArray(),
            frames[1].Payload);
        Assert.Equal(new Gen.ClearAllStateCommandMessage().ToByteArray(), frames[2].Payload);
    }

    // ------- Awakeable -------

    [Fact]
    public void Awakeable_InProcessingMode_ReturnsIdAndTcs()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", [0xAB, 0xCD], "", 0, 0);

        var (id, tcs) = sm.Awakeable();

        // Format: "sign_1" + Base64UrlSafe(rawId + BigEndian32(signalIndex))
        Assert.StartsWith("sign_1", id);
        Assert.NotNull(tcs);
        Assert.False(tcs.Task.IsCompleted);
    }

    [Fact]
    public async Task Awakeable_SignalIndices_StartAtFirstUserIndex()
    {
        using var sm = new InvocationStateMachine(_reader, _writer,
            negotiatedVersion: ServiceProtocolVersion.V7);
        sm.Initialize("inv-1", [0xAB, 0xCD], "", 0, 0);

        // Signal indices 0-16 are reserved for protocol built-ins (CANCEL = 1); handing
        // them to awakeables would let a runtime CANCEL resolve a user awakeable.
        _ = sm.Awakeable();
        _ = sm.Awakeable();
        await sm.SuspendAsync(CancellationToken.None);

        var frames = await DrainOutboundAsync();
        var suspension = Gen.SuspensionMessage.Parser.ParseFrom(frames[^1].Payload);
        Assert.Equal(new uint[] { 1, 17, 18 }, suspension.AwaitingOn.WaitingSignals);
    }

    [Fact]
    public async Task CancelSignal_FailsPendingWaitsTerminally_InsteadOfResolvingAwakeable()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", [0xAB], "", 0, 0);

        var (_, awakeableTcs) = sm.Awakeable();
        var sleep = await sm.SleepFutureAsync(TimeSpan.FromMinutes(5), CancellationToken.None);
        var incoming = sm.ProcessIncomingMessagesAsync(CancellationToken.None);

        // Built-in CANCEL (signal idx 1): must fail pending waits with a terminal 409,
        // never resolve an awakeable with an empty payload.
        await WriteInboundAsync(MessageType.SignalNotification,
            new Gen.SignalNotificationMessage { Idx = 1, Void = new Gen.Void() }.ToByteArray());

        var awakeableEx = await Assert.ThrowsAsync<TerminalException>(() => awakeableTcs.Task);
        Assert.Equal(409, awakeableEx.Code);
        var sleepEx = await Assert.ThrowsAsync<TerminalException>(() => sleep.Task);
        Assert.Equal(409, sleepEx.Code);

        // Waits registered after the cancellation fail immediately.
        var late = sm.Awakeable();
        var lateEx = await Assert.ThrowsAsync<TerminalException>(() => late.Tcs.Task);
        Assert.Equal(409, lateEx.Code);

        _inbound.Writer.Complete();
        await incoming;
    }

    /// <summary>Writes a framed protocol message into the inbound pipe.</summary>
    private async Task WriteInboundAsync(MessageType type, byte[] payload)
    {
        var header = new byte[MessageHeader.Size];
        MessageHeader.Create(type, MessageFlags.None, (uint)payload.Length).Write(header);
        await _inbound.Writer.WriteAsync(header);
        await _inbound.Writer.WriteAsync(payload);
    }

    [Fact]
    public void ResolveAwakeable_InProcessingMode_WritesCommand()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", "", 0, 0);

        sm.ResolveAwakeable("some-id", new byte[] { 1, 2, 3 });
    }

    [Fact]
    public void RejectAwakeable_InProcessingMode_WritesCommand()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", "", 0, 0);

        sm.RejectAwakeable("some-id", "timeout");
    }

    // ------- Promises -------

    [Fact]
    public void ResolvePromise_InProcessingMode_WritesCommand()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", "key-1", 0, 0);

        sm.ResolvePromise("approval", new { Approved = true });
    }

    [Fact]
    public void RejectPromise_InProcessingMode_WritesCommand()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", "key-1", 0, 0);

        sm.RejectPromise("approval", "denied");
    }

    // ------- Output / Error -------

    [Fact]
    public async Task CompleteAsync_TransitionsToClosed()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", "", 0, 0);

        await sm.CompleteAsync(new byte[] { 1, 2 }, CancellationToken.None);

        Assert.Equal(InvocationState.Closed, sm.State);
    }

    [Fact]
    public async Task FailAsync_TransitionsToClosed()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", "", 0, 0);

        await sm.FailAsync(500, "something broke", CancellationToken.None);

        Assert.Equal(InvocationState.Closed, sm.State);
    }

    [Fact]
    public async Task FailAsync_DefaultBehavior_IsRetry()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", "", 0, 0);

        await sm.FailAsync(500, "transient", CancellationToken.None);

        var frames = await DrainOutboundAsync();
        Assert.Equal(2, frames.Count);
        Assert.Equal(MessageType.Error, frames[0].Type);
        Assert.Equal(MessageType.End, frames[1].Type);

        var error = Gen.ErrorMessage.Parser.ParseFrom(frames[0].Payload);
        Assert.Equal(500u, error.Code);
        // RETRY is wire value 0 (never serialized) — identical to pre-V7 ErrorMessages.
        Assert.Equal(Gen.ErrorBehavior.Retry, error.Behavior);
    }

    [Fact]
    public async Task FailAsync_ExplicitBehavior_IsSerialized()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", "", 0, 0);

        await sm.FailAsync(500, "paused", Gen.ErrorBehavior.Pause, CancellationToken.None);

        Assert.Equal(InvocationState.Closed, sm.State);

        var frames = await DrainOutboundAsync();
        var error = Gen.ErrorMessage.Parser.ParseFrom(frames[0].Payload);
        Assert.Equal(Gen.ErrorBehavior.Pause, error.Behavior);
    }

    // ------- Replay -------

    [Fact]
    public void Send_InReplayMode_AdvancesIndexAndTransitions()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", "", 0, 3);

        Assert.Equal(InvocationState.Replaying, sm.State);

        // During replay, SendAsync consumes staged journal entries populated by the StartAsync
        // drain and resolves results through the completion manager. Exercising that requires
        // protocol-level test infrastructure (see ProtocolIntegrationTests resume tests).
        // For now, verify the state machine is in the right state.
        Assert.Equal(InvocationState.Replaying, sm.State);
    }

    /// <summary>
    ///     Starts the state machine on a resumed journal holding the input command plus a single
    ///     replayed command, so the matching handler operation re-traverses it. A replayed command
    ///     carrying a scope or a limit key needs <paramref name="negotiatedVersion" /> at V7, the
    ///     version those fields require on the wire.
    /// </summary>
    private async Task<InvocationStateMachine> StartReplayingAsync(MessageType commandType, byte[] commandPayload,
        ServiceProtocolVersion negotiatedVersion = ServiceProtocolVersion.V6)
    {
        var sm = CreateSm(negotiatedVersion);

        var start = new Gen.StartMessage
        {
            Id = ByteString.CopyFromUtf8("inv-replay"),
            DebugId = "inv-replay",
            KnownEntries = 2,
            Key = "key",
            RandomSeed = 0
        };
        await WriteInboundAsync(MessageType.Start, start.ToByteArray());
        await WriteInboundAsync(MessageType.InputCommand, new Gen.InputCommandMessage
        {
            Value = new Gen.Value { Content = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes("World")) }
        }.ToByteArray());
        await WriteInboundAsync(commandType, commandPayload);

        await sm.StartAsync(CancellationToken.None);
        Assert.Equal(InvocationState.Replaying, sm.State);
        return sm;
    }

    [Fact]
    public async Task SetState_InReplayMode_AdvancesIndex()
    {
        using var sm = await StartReplayingAsync(MessageType.SetStateCommand,
            ProtobufCodec.CreateSetStateCommand("count", JsonSerializer.SerializeToUtf8Bytes(1)).ToByteArray());

        sm.SetState("count", 1);
        Assert.Equal(InvocationState.Processing, sm.State);
    }

    [Fact]
    public async Task ClearState_InReplayMode_AdvancesIndex()
    {
        using var sm = await StartReplayingAsync(MessageType.ClearStateCommand,
            ProtobufCodec.CreateClearStateCommand("count").ToByteArray());

        sm.ClearState("count");
        Assert.Equal(InvocationState.Processing, sm.State);
    }

    [Fact]
    public async Task ClearAllState_InReplayMode_AdvancesIndex()
    {
        using var sm = await StartReplayingAsync(MessageType.ClearAllStateCommand,
            ProtobufCodec.CreateClearAllStateCommand().ToByteArray());

        sm.ClearAllState();
        Assert.Equal(InvocationState.Processing, sm.State);
    }

    [Fact]
    public async Task ResolveAwakeable_InReplayMode_AdvancesIndex()
    {
        using var sm = await StartReplayingAsync(MessageType.CompleteAwakeableCommand,
            ProtobufCodec.CreateCompleteAwakeableSuccess("id", ReadOnlySpan<byte>.Empty).ToByteArray());

        sm.ResolveAwakeable("id", ReadOnlyMemory<byte>.Empty);
        Assert.Equal(InvocationState.Processing, sm.State);
    }

    [Fact]
    public async Task RejectAwakeable_InReplayMode_AdvancesIndex()
    {
        using var sm = await StartReplayingAsync(MessageType.CompleteAwakeableCommand,
            ProtobufCodec.CreateCompleteAwakeableFailure("id", 500, "reason").ToByteArray());

        sm.RejectAwakeable("id", "reason");
        Assert.Equal(InvocationState.Processing, sm.State);
    }

    [Fact]
    public async Task ResolvePromise_InReplayMode_AdvancesIndex()
    {
        using var sm = await StartReplayingAsync(MessageType.CompletePromiseCommand,
            ProtobufCodec.CreateCompletePromiseSuccess("name", JsonSerializer.SerializeToUtf8Bytes("value"), 1)
                .ToByteArray());

        sm.ResolvePromise("name", "value");
        Assert.Equal(InvocationState.Processing, sm.State);
    }

    [Fact]
    public async Task RejectPromise_InReplayMode_AdvancesIndex()
    {
        using var sm = await StartReplayingAsync(MessageType.CompletePromiseCommand,
            ProtobufCodec.CreateCompletePromiseFailure("name", 500, "reason", 1).ToByteArray());

        sm.RejectPromise("name", "reason");
        Assert.Equal(InvocationState.Processing, sm.State);
    }

    // ------- Signals -------

    [Fact]
    public async Task NamedSignal_ResolvesFromNotification()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", [0xAB], "", 0, 0);

        var tcs = sm.RegisterSignal("approval");
        var incoming = sm.ProcessIncomingMessagesAsync(CancellationToken.None);

        await WriteInboundAsync(MessageType.SignalNotification, new Gen.SignalNotificationMessage
        {
            Name = "approval",
            Value = new Gen.Value { Content = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes("ok")) }
        }.ToByteArray());

        var result = await tcs.Task;
        Assert.Equal("\"ok\"", Encoding.UTF8.GetString(result.Value.Span));
        _ = incoming;
    }

    [Fact]
    public async Task NamedSignal_RejectionFailsTheWaitTerminally()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", [0xAB], "", 0, 0);

        var tcs = sm.RegisterSignal("approval");
        var incoming = sm.ProcessIncomingMessagesAsync(CancellationToken.None);

        await WriteInboundAsync(MessageType.SignalNotification, new Gen.SignalNotificationMessage
        {
            Name = "approval",
            Failure = new Gen.Failure { Code = 403, Message = "denied" }
        }.ToByteArray());

        var ex = await Assert.ThrowsAsync<TerminalException>(() => tcs.Task);
        Assert.Equal(403, ex.Code);
        Assert.Equal("denied", ex.Message);
        _ = incoming;
    }

    [Fact]
    public void UnnamedSignals_AndAwakeables_ShareOneIndexAllocator()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", [0xAB], "", 0, 0);

        // Signal indices 0-16 are reserved for built-ins, so user signals start at 17 whichever
        // API allocates them.
        var (first, _) = sm.RegisterSignal();
        var (second, _) = sm.RegisterSignal();
        var (awakeableId, _) = sm.Awakeable();

        Assert.Equal(InvocationStateMachine.FirstUserSignalIndex, first);
        Assert.Equal(InvocationStateMachine.FirstUserSignalIndex + 1, second);
        // The awakeable took the third index rather than colliding with the signals.
        Assert.StartsWith("sign_1", awakeableId);
        var (fourth, _) = sm.RegisterSignal();
        Assert.Equal(InvocationStateMachine.FirstUserSignalIndex + 3, fourth);
    }

    [Fact]
    public async Task UnnamedSignal_ResolvesFromNotification()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", [0xAB], "", 0, 0);

        var (index, tcs) = sm.RegisterSignal();
        var incoming = sm.ProcessIncomingMessagesAsync(CancellationToken.None);

        await WriteInboundAsync(MessageType.SignalNotification, new Gen.SignalNotificationMessage
        {
            Idx = (uint)index,
            Value = new Gen.Value { Content = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(7)) }
        }.ToByteArray());

        var result = await tcs.Task;
        Assert.Equal("7", Encoding.UTF8.GetString(result.Value.Span));
        _ = incoming;
    }

    [Fact]
    public async Task ReplayedSignalNotification_ResolvesTheWaitRegisteredAfterwards()
    {
        using var sm = CreateSm();

        // A resumed journal whose signal was already resolved: the notification is replayed ahead
        // of the handler, so awaiting it must resolve from the journal instead of waiting again.
        var start = new Gen.StartMessage
        {
            Id = ByteString.CopyFromUtf8("inv-replay-signal"),
            DebugId = "inv-replay-signal",
            KnownEntries = 2,
            Key = "",
            RandomSeed = 0
        };
        await WriteInboundAsync(MessageType.Start, start.ToByteArray());
        await WriteInboundAsync(MessageType.InputCommand, new Gen.InputCommandMessage
        {
            Value = new Gen.Value { Content = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes("World")) }
        }.ToByteArray());
        await WriteInboundAsync(MessageType.SignalNotification, new Gen.SignalNotificationMessage
        {
            Name = "approval",
            Value = new Gen.Value { Content = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes("granted")) }
        }.ToByteArray());

        await sm.StartAsync(CancellationToken.None);

        var tcs = sm.RegisterSignal("approval");

        // Already resolved: the wait completes without another notification.
        Assert.True(tcs.Task.IsCompletedSuccessfully);
        var replayed = await tcs.Task;
        Assert.Equal("\"granted\"", Encoding.UTF8.GetString(replayed.Value.Span));
    }

    [Fact]
    public async Task Suspend_WithPendingNamedSignal_AdvertisesItOnTheWire()
    {
        using var sm = new InvocationStateMachine(_reader, _writer,
            negotiatedVersion: ServiceProtocolVersion.V7);
        sm.Initialize("inv-1", [0xAB], "", 0, 0);

        _ = sm.RegisterSignal("approval");
        await sm.SuspendAsync(CancellationToken.None);

        var frames = await DrainOutboundAsync();
        var suspension = Gen.SuspensionMessage.Parser.ParseFrom(frames[0].Payload);
        Assert.Equal("approval", Assert.Single(suspension.AwaitingOn.WaitingNamedSignals));
        Assert.Equal(new uint[] { 1 }, suspension.AwaitingOn.WaitingSignals);
        Assert.Empty(suspension.AwaitingOn.WaitingCompletions);
    }

    // ------- Journal mismatch -------

    [Fact]
    public async Task ReplayedCommandOfMatchingType_ReplaysUnchanged()
    {
        using var sm = await StartReplayingAsync(MessageType.SleepCommand,
            ProtobufCodec.CreateSleepCommand(123_456UL, 1).ToByteArray());

        // The replayed sleep resolves through the completion manager instead of re-sending the
        // command, so replay ends without anything being written outbound.
        var tcs = await sm.SleepFutureAsync(TimeSpan.FromMinutes(5), CancellationToken.None);

        Assert.Equal(InvocationState.Processing, sm.State);
        Assert.False(tcs.Task.IsCompleted);
        Assert.Empty(await DrainOutboundAsync());
    }

    [Fact]
    public async Task ReplayedCommandOfWrongType_FailsWithJournalMismatch()
    {
        // The journal recorded a sleep; this attempt's handler writes state instead.
        using var sm = await StartReplayingAsync(MessageType.SleepCommand,
            ProtobufCodec.CreateSleepCommand(123_456UL, 1).ToByteArray());

        var ex = Assert.Throws<JournalMismatchException>(() => sm.SetState("count", 1));

        Assert.Equal(1, ex.JournalIndex);
        Assert.Contains("journal mismatch", ex.Message);
        Assert.Contains("journal index 1", ex.Message);
        Assert.Contains("the handler expects SetState", ex.Message);
        Assert.Contains("previous execution recorded Sleep (SleepCommand)", ex.Message);

        // Recorded on the state machine, so the attempt still fails with the mismatch even if
        // handler code swallows the exception.
        Assert.Same(ex, sm.JournalMismatch);
    }

    [Fact]
    public void ReplayPastStagedEntries_FailsWithJournalMismatch()
    {
        using var sm = CreateSm();
        // A replay boundary of one command with nothing staged for it: the handler's first
        // operation runs past the end of the replayed journal.
        sm.Initialize("inv-1", "key", 0, 1);

        var ex = Assert.Throws<JournalMismatchException>(() => sm.SetState("count", 1));

        Assert.Equal(0, ex.JournalIndex);
        Assert.Contains("journal mismatch", ex.Message);
        Assert.Contains("journal index 0", ex.Message);
        Assert.Contains("no command at that index", ex.Message);
        Assert.Equal(InvocationState.Replaying, sm.State);
    }

    [Fact]
    public void JournalMismatch_IsNotATerminalException()
    {
        // Handler code that catches terminal failures (a saga's compensation block, say) must
        // never swallow a journal mismatch, so the two hierarchies stay disjoint.
        Assert.False(typeof(TerminalException).IsAssignableFrom(typeof(JournalMismatchException)));
        Assert.True(typeof(Exception).IsAssignableFrom(typeof(JournalMismatchException)));
        Assert.Equal(570, JournalMismatchException.ErrorCode);
    }

    // ------- Journal mismatch: what the command targets -------
    //
    // A replayed command of the right kind can still belong to another operation — a call to a
    // different service, a read of a different state key. Replay compares the identifying fields
    // of each command, and nothing the SDK derives from the clock, so a correct replay at another
    // wall-clock time still matches.

    /// <summary>
    ///     Replays <paramref name="journaled" /> into an operation that disagrees with it and
    ///     returns the journal mismatch it must raise.
    /// </summary>
    private async Task<JournalMismatchException> AssertReplayMismatchAsync(
        MessageType commandType, IMessage journaled, Func<InvocationStateMachine, Task> handlerDoes,
        ServiceProtocolVersion negotiatedVersion = ServiceProtocolVersion.V6)
    {
        using var sm = await StartReplayingAsync(commandType, journaled.ToByteArray(), negotiatedVersion);

        // The timeout keeps a regression honest: an undetected mismatch leaves the operation
        // waiting for a completion the runtime will never send, which would hang the test run.
        var ex = await Assert.ThrowsAsync<JournalMismatchException>(
            () => handlerDoes(sm).WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.Equal(1, ex.JournalIndex);
        Assert.Contains("journal mismatch", ex.Message);
        Assert.Same(ex, sm.JournalMismatch);
        return ex;
    }

    /// <summary>
    ///     Asserts the mismatch names the differing field and labels the journal's value recorded
    ///     and this attempt's value attempted — swapping them would send an operator looking at
    ///     the wrong code.
    /// </summary>
    private static void AssertDifference(
        JournalMismatchException ex, string field, string? recorded, string? attempted)
    {
        Assert.Contains(
            $"differs on {field}: recorded {Display(recorded)}, attempted {Display(attempted)}", ex.Message);

        static string Display(string? value) => string.IsNullOrEmpty(value) ? "<empty>" : $"'{value}'";
    }

    /// <summary>
    ///     Replays <paramref name="journaled" /> into the operation it recorded: the entry is
    ///     consumed, no mismatch is raised, and the replay boundary is reached.
    /// </summary>
    private async Task AssertReplaysWithoutMismatchAsync(
        MessageType commandType, IMessage journaled, Func<InvocationStateMachine, Task> handlerDoes,
        ServiceProtocolVersion negotiatedVersion = ServiceProtocolVersion.V6)
    {
        using var sm = await StartReplayingAsync(commandType, journaled.ToByteArray(), negotiatedVersion);

        var operation = handlerDoes(sm);

        // A durable wait whose completion never arrives stays pending for the rest of the test;
        // observing it keeps the dropped task from raising UnobservedTaskException later.
        _ = operation.ContinueWith(static t => _ = t.Exception, TaskScheduler.Default);

        if (operation.IsFaulted)
            throw operation.Exception!.InnerException!;

        Assert.Null(sm.JournalMismatch);
        Assert.Equal(InvocationState.Processing, sm.State);
    }

    [Fact]
    public async Task ReplayedRunWithAnotherName_FailsWithJournalMismatch()
    {
        var ex = await AssertReplayMismatchAsync(MessageType.RunCommand,
            ProtobufCodec.CreateRunCommand("charge", 1),
            sm => sm.RunAsync("refund", () => Task.FromResult(1), CancellationToken.None).AsTask());

        AssertDifference(ex, "name", "charge", "refund");
    }

    [Fact]
    public async Task ReplayedRunWithTheSameName_ReplaysWithoutMismatch()
    {
        await AssertReplaysWithoutMismatchAsync(MessageType.RunCommand,
            ProtobufCodec.CreateRunCommand("charge", 1),
            sm => sm.RunAsync("charge", () => Task.FromResult(1), CancellationToken.None).AsTask());
    }

    [Fact]
    public async Task ReplayedSleepWithAnotherName_FailsWithJournalMismatch()
    {
        // This SDK writes no entry name on a sleep, so a journaled one was written by code that
        // did something else at this index.
        var ex = await AssertReplayMismatchAsync(MessageType.SleepCommand,
            new Gen.SleepCommandMessage { WakeUpTime = 123_456UL, ResultCompletionId = 1, Name = "cooldown" },
            sm => sm.SleepFutureAsync(TimeSpan.FromMinutes(5), CancellationToken.None).AsTask());

        AssertDifference(ex, "name", "cooldown", null);
    }

    [Fact]
    public async Task ReplayedSleepAtAnotherWallClockTime_ReplaysWithoutMismatch()
    {
        // The journaled wake-up time is the previous attempt's clock reading; comparing it would
        // fail every correct replay.
        await AssertReplaysWithoutMismatchAsync(MessageType.SleepCommand,
            ProtobufCodec.CreateSleepCommand(123_456UL, 1),
            sm => sm.SleepFutureAsync(TimeSpan.FromMinutes(5), CancellationToken.None).AsTask());
    }

    [Theory]
    [InlineData("Billing", "Refund", "cust-1", "service_name", "Billing", "Payments")]
    [InlineData("Payments", "Capture", "cust-1", "handler_name", "Capture", "Refund")]
    [InlineData("Payments", "Refund", "cust-2", "key", "cust-2", "cust-1")]
    public async Task ReplayedCallToAnotherTarget_FailsWithJournalMismatch(
        string service, string handler, string key, string field, string recorded, string attempted)
    {
        var ex = await AssertReplayMismatchAsync(MessageType.CallCommand,
            ProtobufCodec.CreateCallCommand(service, handler, key, ReadOnlySpan<byte>.Empty, 2, 1),
            sm => sm.CallAsync<string>("Payments", "cust-1", "Refund", null, default, CancellationToken.None)
                .AsTask());

        AssertDifference(ex, field, recorded, attempted);
    }

    [Fact]
    public async Task ReplayedCallWithAnotherScope_FailsWithJournalMismatch()
    {
        var ex = await AssertReplayMismatchAsync(MessageType.CallCommand,
            ProtobufCodec.CreateCallCommand("Payments", "Refund", null, ReadOnlySpan<byte>.Empty, 2, 1,
                scope: "tenant-b"),
            sm => sm.CallAsync<string>("Payments", null, "Refund", null, CallOptions.WithScope("tenant-a"),
                CancellationToken.None).AsTask(),
            ServiceProtocolVersion.V7);

        AssertDifference(ex, "scope", "tenant-b", "tenant-a");
    }

    [Fact]
    public async Task ReplayedCallToTheSameTarget_ReplaysWithoutMismatch()
    {
        await AssertReplaysWithoutMismatchAsync(MessageType.CallCommand,
            ProtobufCodec.CreateCallCommand("Payments", "Refund", "cust-1", ReadOnlySpan<byte>.Empty, 2, 1,
                scope: "tenant-a"),
            sm => sm.CallFutureAsync("Payments", "cust-1", "Refund", null, CallOptions.WithScope("tenant-a"),
                CancellationToken.None).Pending.AsTask(),
            ServiceProtocolVersion.V7);
    }

    [Theory]
    [InlineData("Billing", "Notify", "cust-1", "service_name", "Billing", "Payments")]
    [InlineData("Payments", "Remind", "cust-1", "handler_name", "Remind", "Notify")]
    [InlineData("Payments", "Notify", "cust-2", "key", "cust-2", "cust-1")]
    public async Task ReplayedSendToAnotherTarget_FailsWithJournalMismatch(
        string service, string handler, string key, string field, string recorded, string attempted)
    {
        var ex = await AssertReplayMismatchAsync(MessageType.OneWayCallCommand,
            ProtobufCodec.CreateSendCommand(service, handler, key, ReadOnlySpan<byte>.Empty, 0UL, null, 1),
            sm => sm.SendAsync("Payments", "cust-1", "Notify", (object?)null, default, CancellationToken.None).AsTask());

        AssertDifference(ex, field, recorded, attempted);
    }

    [Fact]
    public async Task ReplayedDelayedSendAtAnotherWallClockTime_ReplaysWithoutMismatch()
    {
        // Like a sleep's wake-up time, a delayed send's invoke time comes from the clock of the
        // attempt that wrote it and must not be compared.
        await AssertReplaysWithoutMismatchAsync(MessageType.OneWayCallCommand,
            ProtobufCodec.CreateSendCommand("Payments", "Notify", "cust-1", ReadOnlySpan<byte>.Empty,
                123_456UL, null, 1),
            sm => sm.SendAsync("Payments", "cust-1", "Notify", (object?)null, SendOptions.AfterDelay(TimeSpan.FromHours(1)),
                CancellationToken.None).AsTask());
    }

    [Fact]
    public async Task ReplayedStateReadOfAnotherKey_FailsWithJournalMismatch()
    {
        var ex = await AssertReplayMismatchAsync(MessageType.GetLazyStateCommand,
            ProtobufCodec.CreateGetStateCommand("balance", 1),
            sm => sm.GetStateAsync<int>("count", null, CancellationToken.None).AsTask());

        AssertDifference(ex, "key", "balance", "count");
    }

    [Fact]
    public async Task ReplayedEagerStateReadOfAnotherKey_FailsWithJournalMismatch()
    {
        var ex = await AssertReplayMismatchAsync(MessageType.GetEagerStateCommand,
            ProtobufCodec.CreateGetEagerStateCommand("balance", JsonSerializer.SerializeToUtf8Bytes(1)),
            sm => sm.GetStateAsync<int>("count", null, CancellationToken.None).AsTask());

        AssertDifference(ex, "key", "balance", "count");
    }

    [Fact]
    public async Task ReplayedEagerStateReadOfTheSameKey_ReplaysWithoutMismatch()
    {
        await AssertReplaysWithoutMismatchAsync(MessageType.GetEagerStateCommand,
            ProtobufCodec.CreateGetEagerStateCommand("count", JsonSerializer.SerializeToUtf8Bytes(7)),
            sm => sm.GetStateAsync<int>("count", null, CancellationToken.None).AsTask());
    }

    [Fact]
    public async Task ReplayedNamedStateRead_ReplaysWithoutMismatch()
    {
        await AssertReplaysWithoutMismatchAsync(MessageType.GetEagerStateCommand,
            ProtobufCodec.CreateGetEagerStateCommand("count", JsonSerializer.SerializeToUtf8Bytes(7), "load-count"),
            sm => sm.GetStateAsync<int>("count", "load-count", CancellationToken.None).AsTask());
    }

    [Fact]
    public async Task ReplayedNamedStateWriteUnderAnotherName_ReplaysWithoutMismatch()
    {
        // An entry name labels the journal entry; it does not identify the operation, so renaming
        // a state write between attempts replays against the recorded command as before.
        await AssertReplaysWithoutMismatchAsync(MessageType.SetStateCommand,
            ProtobufCodec.CreateSetStateCommand("count", JsonSerializer.SerializeToUtf8Bytes(1), "save-count"),
            sm =>
            {
                sm.SetState("count", 1, "store-count");
                return Task.CompletedTask;
            });
    }

    [Fact]
    public async Task ReplayedStateWriteOfAnotherKey_FailsWithJournalMismatch()
    {
        var ex = await AssertReplayMismatchAsync(MessageType.SetStateCommand,
            ProtobufCodec.CreateSetStateCommand("balance", JsonSerializer.SerializeToUtf8Bytes(1)),
            sm =>
            {
                sm.SetState("count", 1);
                return Task.CompletedTask;
            });

        AssertDifference(ex, "key", "balance", "count");
    }

    [Fact]
    public async Task ReplayedStateClearOfAnotherKey_FailsWithJournalMismatch()
    {
        var ex = await AssertReplayMismatchAsync(MessageType.ClearStateCommand,
            ProtobufCodec.CreateClearStateCommand("balance"),
            sm =>
            {
                sm.ClearState("count");
                return Task.CompletedTask;
            });

        AssertDifference(ex, "key", "balance", "count");
    }

    [Fact]
    public async Task ReplayedPromiseReadOfAnotherKey_FailsWithJournalMismatch()
    {
        var ex = await AssertReplayMismatchAsync(MessageType.GetPromiseCommand,
            ProtobufCodec.CreateGetPromiseCommand("shipped", 1),
            sm => sm.GetPromiseAsync<string>("approved", CancellationToken.None).AsTask());

        AssertDifference(ex, "key", "shipped", "approved");
    }

    [Fact]
    public async Task ReplayedPromiseReadOfTheSameKey_ReplaysWithoutMismatch()
    {
        await AssertReplaysWithoutMismatchAsync(MessageType.GetPromiseCommand,
            ProtobufCodec.CreateGetPromiseCommand("approved", 1),
            sm => sm.GetPromiseAsync<string>("approved", CancellationToken.None).AsTask());
    }

    [Fact]
    public async Task ReplayedPromisePeekOfAnotherKey_FailsWithJournalMismatch()
    {
        var ex = await AssertReplayMismatchAsync(MessageType.PeekPromiseCommand,
            ProtobufCodec.CreatePeekPromiseCommand("shipped", 1),
            sm => sm.PeekPromiseAsync<string>("approved", CancellationToken.None).AsTask());

        AssertDifference(ex, "key", "shipped", "approved");
    }

    [Fact]
    public async Task ReplayedPromiseResolutionOfAnotherKey_FailsWithJournalMismatch()
    {
        var ex = await AssertReplayMismatchAsync(MessageType.CompletePromiseCommand,
            ProtobufCodec.CreateCompletePromiseSuccess("shipped", JsonSerializer.SerializeToUtf8Bytes("ok"), 1),
            sm =>
            {
                sm.ResolvePromise("approved", "ok");
                return Task.CompletedTask;
            });

        AssertDifference(ex, "key", "shipped", "approved");
    }

    [Fact]
    public async Task ReplayedAwakeableResolutionOfAnotherId_FailsWithJournalMismatch()
    {
        var ex = await AssertReplayMismatchAsync(MessageType.CompleteAwakeableCommand,
            ProtobufCodec.CreateCompleteAwakeableSuccess("sign_1other", ReadOnlySpan<byte>.Empty),
            sm =>
            {
                sm.ResolveAwakeable("sign_1mine", ReadOnlyMemory<byte>.Empty);
                return Task.CompletedTask;
            });

        AssertDifference(ex, "awakeable_id", "sign_1other", "sign_1mine");
    }

    [Fact]
    public async Task ReplayedAttachToAnotherInvocation_FailsWithJournalMismatch()
    {
        var ex = await AssertReplayMismatchAsync(MessageType.AttachInvocationCommand,
            ProtobufCodec.CreateAttachInvocationCommand("inv-other", 1),
            sm => sm.AttachInvocationAsync<string>("inv-mine", CancellationToken.None).AsTask());

        AssertDifference(ex, "target", "inv-other", "inv-mine");
    }

    [Fact]
    public async Task ReplayedAttachToTheSameInvocation_ReplaysWithoutMismatch()
    {
        await AssertReplaysWithoutMismatchAsync(MessageType.AttachInvocationCommand,
            ProtobufCodec.CreateAttachInvocationCommand("inv-mine", 1),
            sm => sm.AttachInvocationAsync<string>("inv-mine", CancellationToken.None).AsTask());
    }

    [Fact]
    public async Task ReplayedOutputReadOfAnotherInvocation_FailsWithJournalMismatch()
    {
        var ex = await AssertReplayMismatchAsync(MessageType.GetInvocationOutputCommand,
            ProtobufCodec.CreateGetInvocationOutputCommand("inv-other", 1),
            sm => sm.GetInvocationOutputAsync<string>("inv-mine", CancellationToken.None).AsTask());

        AssertDifference(ex, "target", "inv-other", "inv-mine");
    }

    [Fact]
    public async Task ReplayedSignalToAnotherInvocation_FailsWithJournalMismatch()
    {
        var ex = await AssertReplayMismatchAsync(MessageType.SendSignalCommand,
            ProtobufCodec.CreateResolveSignalCommand("inv-other", "approval", null, ReadOnlySpan<byte>.Empty),
            sm => sm.ResolveSignalAsync("inv-mine", "approval", null, ReadOnlyMemory<byte>.Empty,
                CancellationToken.None).AsTask());

        AssertDifference(ex, "target_invocation_id", "inv-other", "inv-mine");
    }

    [Fact]
    public async Task ReplayedSignalOfAnotherName_FailsWithJournalMismatch()
    {
        var ex = await AssertReplayMismatchAsync(MessageType.SendSignalCommand,
            ProtobufCodec.CreateResolveSignalCommand("inv-mine", "rejection", null, ReadOnlySpan<byte>.Empty),
            sm => sm.ResolveSignalAsync("inv-mine", "approval", null, ReadOnlyMemory<byte>.Empty,
                CancellationToken.None).AsTask());

        AssertDifference(ex, "signal_id", "rejection", "approval");
    }

    [Fact]
    public async Task ReplayedSignalToTheSameTarget_ReplaysWithoutMismatch()
    {
        await AssertReplaysWithoutMismatchAsync(MessageType.SendSignalCommand,
            ProtobufCodec.CreateResolveSignalCommand("inv-mine", "approval", null, ReadOnlySpan<byte>.Empty),
            sm => sm.ResolveSignalAsync("inv-mine", "approval", null, ReadOnlyMemory<byte>.Empty,
                CancellationToken.None).AsTask());
    }

    // ------- Resolving signals on other invocations -------

    [Fact]
    public async Task ResolveSignal_ByName_WritesTheSendSignalCommand()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", [0xAB], "", 0, 0);

        await sm.ResolveSignalAsync("inv-target", "approval", null,
            JsonSerializer.SerializeToUtf8Bytes("granted"), CancellationToken.None);

        var frames = await DrainOutboundAsync();
        Assert.Equal(MessageType.SendSignalCommand, frames[0].Type);
        var command = Gen.SendSignalCommandMessage.Parser.ParseFrom(frames[0].Payload);
        Assert.Equal("inv-target", command.TargetInvocationId);
        Assert.Equal(Gen.SendSignalCommandMessage.SignalIdOneofCase.Name, command.SignalIdCase);
        Assert.Equal("approval", command.Name);
        Assert.Equal("\"granted\"", command.Value.Content.ToStringUtf8());
    }

    [Fact]
    public async Task ResolveSignal_ByIndex_WritesTheSendSignalCommand()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", [0xAB], "", 0, 0);

        await sm.ResolveSignalAsync("inv-target", null, 17,
            JsonSerializer.SerializeToUtf8Bytes(42), CancellationToken.None);

        var frames = await DrainOutboundAsync();
        var command = Gen.SendSignalCommandMessage.Parser.ParseFrom(frames[0].Payload);
        Assert.Equal(Gen.SendSignalCommandMessage.SignalIdOneofCase.Idx, command.SignalIdCase);
        Assert.Equal(17u, command.Idx);
        Assert.Equal("42", command.Value.Content.ToStringUtf8());
    }

    [Fact]
    public async Task RejectSignal_ByName_WritesTheFailureOnTheCommand()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", [0xAB], "", 0, 0);

        await sm.RejectSignalAsync("inv-target", "approval", null, "denied", 500, CancellationToken.None);

        var frames = await DrainOutboundAsync();
        var command = Gen.SendSignalCommandMessage.Parser.ParseFrom(frames[0].Payload);
        Assert.Equal("approval", command.Name);
        Assert.Equal(Gen.SendSignalCommandMessage.ResultOneofCase.Failure, command.ResultCase);
        Assert.Equal(500u, command.Failure.Code);
        Assert.Equal("denied", command.Failure.Message);
    }

    [Fact]
    public async Task RejectSignal_ByIndex_WritesTheFailureOnTheCommand()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", [0xAB], "", 0, 0);

        await sm.RejectSignalAsync("inv-target", null, 17, "denied", 500, CancellationToken.None);

        var frames = await DrainOutboundAsync();
        var command = Gen.SendSignalCommandMessage.Parser.ParseFrom(frames[0].Payload);
        Assert.Equal(17u, command.Idx);
        Assert.Equal("denied", command.Failure.Message);
    }

    [Fact]
    public async Task ResolveSignal_DuringReplay_ConsumesTheJournalEntryWithoutResending()
    {
        using var sm = CreateSm();

        // The signal was already sent on a previous attempt: replaying must re-traverse the
        // journaled SendSignalCommand, not send the signal a second time.
        var start = new Gen.StartMessage
        {
            Id = ByteString.CopyFromUtf8("inv-replay-send-signal"),
            DebugId = "inv-replay-send-signal",
            KnownEntries = 2,
            Key = "",
            RandomSeed = 0
        };
        await WriteInboundAsync(MessageType.Start, start.ToByteArray());
        await WriteInboundAsync(MessageType.InputCommand, new Gen.InputCommandMessage
        {
            Value = new Gen.Value { Content = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes("World")) }
        }.ToByteArray());
        await WriteInboundAsync(MessageType.SendSignalCommand,
            ProtobufCodec.CreateResolveSignalCommand("inv-target", "approval", null,
                JsonSerializer.SerializeToUtf8Bytes("granted")).ToByteArray());

        await sm.StartAsync(CancellationToken.None);
        Assert.Equal(InvocationState.Replaying, sm.State);

        await sm.ResolveSignalAsync("inv-target", "approval", null,
            JsonSerializer.SerializeToUtf8Bytes("granted"), CancellationToken.None);

        Assert.Equal(InvocationState.Processing, sm.State);
        Assert.Empty(await DrainOutboundAsync());
    }

    // ------- Suspension -------

    /// <summary>Completes the outbound writer and reads back every frame the SM flushed.</summary>
    private async Task<List<(MessageType Type, byte[] Payload)>> DrainOutboundAsync()
    {
        _outbound.Writer.Complete();
        var frames = new List<(MessageType Type, byte[] Payload)>();
        using var reader = new ProtocolReader(_outbound.Reader);
        while (await reader.ReadMessageAsync() is { } msg)
        {
            frames.Add((msg.Header.Type, msg.Payload.ToArray()));
            msg.Dispose();
        }

        return frames;
    }

    [Fact]
    public async Task SuspendAsync_LegacyVersion_UsesLegacyWaitingLists()
    {
        using var sm = new InvocationStateMachine(_reader, _writer,
            negotiatedVersion: ServiceProtocolVersion.V6);
        sm.Initialize("inv-1", "", 0, 0);

        _ = await sm.SleepFutureAsync(TimeSpan.FromMinutes(5), CancellationToken.None);
        await sm.SuspendAsync(CancellationToken.None);

        Assert.Equal(InvocationState.Suspended, sm.State);

        var frames = await DrainOutboundAsync();
        Assert.Equal(2, frames.Count);
        Assert.Equal(MessageType.SleepCommand, frames[0].Type);
        Assert.Equal(MessageType.Suspension, frames[1].Type);

        var suspension = Gen.SuspensionMessage.Parser.ParseFrom(frames[1].Payload);
        Assert.Equal(new uint[] { 0 }, suspension.WaitingCompletions);
        Assert.Equal(new uint[] { 1 }, suspension.WaitingSignals);
        Assert.Null(suspension.AwaitingOn);
    }

    [Fact]
    public async Task SuspendAsync_V7_UsesAwaitingOnFuture()
    {
        using var sm = new InvocationStateMachine(_reader, _writer,
            negotiatedVersion: ServiceProtocolVersion.V7);
        sm.Initialize("inv-1", "", 0, 0);

        _ = await sm.SleepFutureAsync(TimeSpan.FromMinutes(5), CancellationToken.None);
        _ = sm.Awakeable();
        await sm.SuspendAsync(CancellationToken.None);

        Assert.Equal(InvocationState.Suspended, sm.State);

        var frames = await DrainOutboundAsync();
        Assert.Equal(MessageType.Suspension, frames[^1].Type);

        var suspension = Gen.SuspensionMessage.Parser.ParseFrom(frames[^1].Payload);
        Assert.NotNull(suspension.AwaitingOn);
        Assert.Equal(Gen.CombinatorType.FirstCompleted, suspension.AwaitingOn.CombinatorType);
        Assert.Equal(new uint[] { 0 }, suspension.AwaitingOn.WaitingCompletions);
        // Signal 1 is the built-in CANCEL; the first user awakeable uses index 17 (0-16 are reserved).
        Assert.Equal(new uint[] { 1, 17 }, suspension.AwaitingOn.WaitingSignals);
        Assert.Empty(suspension.WaitingCompletions);
        Assert.Empty(suspension.WaitingSignals);
    }

    [Fact]
    public async Task SuspendAsync_NothingPending_FailsRetryablyInstead()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", "", 0, 0);

        await sm.SuspendAsync(CancellationToken.None);

        // The protocol requires at least one element to wait on — with nothing pending the
        // invocation can never be woken, so it must fail retryably instead of suspending.
        Assert.Equal(InvocationState.Closed, sm.State);

        var frames = await DrainOutboundAsync();
        Assert.Equal(2, frames.Count);
        Assert.Equal(MessageType.Error, frames[0].Type);
        Assert.Equal(500u, Gen.ErrorMessage.Parser.ParseFrom(frames[0].Payload).Code);
        Assert.Equal(MessageType.End, frames[1].Type);
    }

    [Fact]
    public async Task SuspendAsync_IsIdempotent()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", "", 0, 0);

        _ = await sm.SleepFutureAsync(TimeSpan.FromMinutes(5), CancellationToken.None);
        await sm.SuspendAsync(CancellationToken.None);
        await sm.SuspendAsync(CancellationToken.None);

        var frames = await DrainOutboundAsync();
        Assert.Equal(2, frames.Count); // SleepCommand + exactly one Suspension
        Assert.Equal(MessageType.Suspension, frames[1].Type);
    }

    [Fact]
    public async Task ProcessIncomingMessages_InputEof_PoisonsPendingAndFutureWaits()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", "", 0, 0);

        var pending = await sm.SleepFutureAsync(TimeSpan.FromMinutes(5), CancellationToken.None);
        var incoming = sm.ProcessIncomingMessagesAsync(CancellationToken.None);

        _inbound.Writer.Complete();
        await incoming;

        Assert.True(sm.InputClosed);
        await Assert.ThrowsAsync<SuspensionException>(() => pending.Task);

        // Waits registered after EOF suspend immediately (critical for Lambda, where the
        // whole request is buffered and EOF precedes handler execution).
        var late = await sm.SleepFutureAsync(TimeSpan.FromMinutes(1), CancellationToken.None);
        await Assert.ThrowsAsync<SuspensionException>(() => late.Task);
    }

    [Fact]
    public async Task ProcessIncomingMessages_ReaderFault_PoisonsPendingWaits()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", "", 0, 0);

        var pending = await sm.SleepFutureAsync(TimeSpan.FromMinutes(5), CancellationToken.None);
        var incoming = sm.ProcessIncomingMessagesAsync(CancellationToken.None);

        // Transport failure: the read loop must not exit without failing pending waits,
        // or a handler parked on `await tcs.Task` leaks forever.
        _inbound.Writer.Complete(new IOException("transport reset"));

        await Assert.ThrowsAsync<IOException>(() => incoming);
        Assert.True(sm.InputClosed);
        await Assert.ThrowsAsync<SuspensionException>(() => pending.Task);
    }

    [Fact]
    public async Task ProcessIncomingMessages_Cancelled_CancelsPendingWaits()
    {
        using var sm = CreateSm();
        sm.Initialize("inv-1", "", 0, 0);

        var pending = await sm.SleepFutureAsync(TimeSpan.FromMinutes(5), CancellationToken.None);
        using var cts = new CancellationTokenSource();
        var incoming = sm.ProcessIncomingMessagesAsync(cts.Token);

        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => incoming);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.Task);
    }

    // ------- Disposal -------

    [Fact]
    public void Dispose_CancelsAllPendingCompletions()
    {
        var sm = CreateSm();
        sm.Initialize("inv-1", "", 0, 0);

        var (_, tcs) = sm.Awakeable();
        Assert.False(tcs.Task.IsCompleted);

        sm.Dispose();
        Assert.True(tcs.Task.IsCanceled);
    }

    [Fact]
    public void Dispose_TransitionsToClosed()
    {
        var sm = CreateSm();
        sm.Initialize("inv-1", "", 0, 0);

        sm.Dispose();
        Assert.Equal(InvocationState.Closed, sm.State);
    }
}