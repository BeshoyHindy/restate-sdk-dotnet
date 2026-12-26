using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Restate.Sdk.Hosting;
using Restate.Sdk.Internal;
using Restate.Sdk.Internal.Protocol;
using Restate.Sdk.Testing;
using Restate.Sdk.Tests.Identity;
using Gen = Restate.Sdk.Internal.Protocol.Generated;

namespace Restate.Sdk.Tests.Wire;

/// <summary>What the log says when something fails: which handler, what happened, and the exception.</summary>
public sealed class FailureLogTests : IAsyncLifetime, IDisposable
{
    private const int InvocationSuspending = 11;
    private const int InvocationFailed = 3;
    private const int TerminalFailure = 7;
    private const int ProtocolError = 8;
    private const int JournalMismatch = 14;
    private const int InputUnreadable = 16;
    private const int ConnectionLost = 9;
    private const int ReaderStopped = 10;
    private const int ReaderFailed = 12;
    private const int LastTryFailed = 18;
    private const int FunctionTimedOut = 19;
    private const int TryFailed = 110;
    private const int RequestEnded = 112;

    private static readonly CapturingLoggerProvider LambdaLog = new();
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);
    private readonly WireHost _host;
    private readonly CapturingLoggerProvider _log = new();

    public FailureLogTests()
    {
        _host = new WireHost(OwnApp(_log)) { Lambda = new LoggedLambda() };
    }

    public Task InitializeAsync()
    {
        return _host.InitializeAsync();
    }

    public Task DisposeAsync()
    {
        return _host.DisposeAsync();
    }

    public void Dispose()
    {
        _log.Dispose();
    }

    [Fact]
    public async Task TerminalFailure_IsLoggedWithItsMessageAndException()
    {
        var error = new TerminalException("order 17 has no lines", 422);

        Assert.Equal("failed 422", await _host.AttemptAsync(WireHost.Invocation(_ => throw error)));

        var entry = Single(TerminalFailure);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains("order 17 has no lines", entry.Message, StringComparison.Ordinal);
        Assert.Contains("422", entry.Message, StringComparison.Ordinal);
        Assert.Same(error, entry.Error);
    }

    [Theory]
    [InlineData(InvocationFailed)]
    [InlineData(TerminalFailure)]
    [InlineData(ProtocolError)]
    [InlineData(JournalMismatch)]
    [InlineData(InputUnreadable)]
    [InlineData(TryFailed)]
    [InlineData(LastTryFailed)]
    public async Task Failure_NamesTheServiceAndTheHandler(int eventId)
    {
        await FailAsync(eventId);

        var entry = _log.Entries.First(entry => entry.EventId == eventId);
        Assert.Contains("service=ScriptedService, handler=Run, invocationId=", entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FailedTryOfAStep_IsAWarningWithTheException()
    {
        var tries = 0;
        TerminalException? seen = null;
        var journal = WireHost.Invocation(async ctx =>
        {
            try
            {
                return await ctx.Run<string>("charge card", () => throw new HttpRequestException($"down {++tries}"), Tries(3));
            }
            catch (TerminalException ex)
            {
                seen = ex;
                return "undone";
            }
        });

        Assert.Equal("output \"undone\"", await _host.AttemptAsync(journal));

        var entries = _log.Entries.Where(entry => entry.EventId is TryFailed or LastTryFailed).ToList();
        Assert.Equal([TryFailed, TryFailed, LastTryFailed], entries.Select(entry => entry.EventId));
        Assert.All(entries, entry => Assert.Equal(LogLevel.Warning, entry.Level));
        Assert.All(entries, entry => Assert.Contains("'charge card'", entry.Message, StringComparison.Ordinal));
        Assert.Equal(["down 1", "down 2", "down 3"], entries.Select(entry => entry.Error?.Message));
        Assert.Same(entries[2].Error, seen?.InnerException);
    }

    [Fact]
    public async Task LastErrorOfAStep_IsTheInnerExceptionInAMockToo()
    {
        var error = new HttpRequestException("down");

        var seen = await Assert.ThrowsAsync<TerminalException>(async () =>
            await new MockContext().Run<string>("charge card", () => throw error, Tries(3)));

        Assert.Same(error, seen.InnerException);
    }

    [Fact]
    public async Task StepThatFailsWithoutAPause_DoesNotFloodTheLog()
    {
        var journal = WireHost.Invocation(async ctx =>
            await ctx.Run<string>("charge card", () => throw new HttpRequestException("down"), Tries(10_000)));

        Assert.Equal("failed 500", await _host.AttemptAsync(journal));

        var warnings = _log.Entries.Count(entry => entry is { EventId: TryFailed, Level: LogLevel.Warning });
        Assert.InRange(warnings, 10, 12); // One more for each minute, on a slow machine.
        Assert.Equal(9_999, _log.Entries.Count(entry => entry.EventId == TryFailed));
        Single(LastTryFailed);
    }

    /// <summary>Without a delay and without an end, a step that fails at once would keep a processor busy.</summary>
    [Fact]
    public async Task StepThatFailsWithoutAPause_PausesAfter10000Tries()
    {
        var journal = WireHost.Invocation(async ctx =>
            await ctx.Run<string>("charge card", () => throw new HttpRequestException("down"), Tries(10_003)));

        Assert.Equal("failed 500", await _host.AttemptAsync(journal));

        var pauses = _log.Entries.Where(entry => entry.EventId == TryFailed)
            .Select(entry => entry.Message.Contains("runs again in 00:00:00.0010000", StringComparison.Ordinal)).ToList();
        Assert.Equal(10_002, pauses.Count);
        Assert.All(pauses[..10_000], Assert.False);
        Assert.All(pauses[10_000..], Assert.True);
    }

    [Fact]
    public void StepThatFailsForHours_IsAWarningOnceAMinute()
    {
        var log = new RetryWarnings();

        var warnings = Enumerable.Range(1, 10_000)
            .Count(tries => log.LevelOf(tries, (tries - 1) * TimeSpan.FromSeconds(5)) == LogLevel.Warning);

        Assert.Equal(10 + 832, warnings); // The first ten, and one for each minute of 14 hours.
    }

    /// <summary>The attempt ends, and the step runs again in the next one. A failure would be stored for good.</summary>
    [Fact]
    public async Task StepThatWaitsForRestate_SuspendsAndDoesNotFail()
    {
        var journal = WireHost.Invocation(async ctx => await ctx.Run("wait", async () =>
        {
            await ctx.Sleep(TimeSpan.FromHours(1));
            return "slept";
        }, Tries(3)));

        Assert.Equal("suspended", await _host.AttemptAsync(journal));

        Assert.DoesNotContain(_log.Entries, entry => entry.EventId is TryFailed or LastTryFailed);
        journal.FinishSleep();
        Assert.Equal("output \"slept\"", await _host.AttemptAsync(journal));
    }

    /// <summary>Restate gets an error and no suspension, so the log has to say the same.</summary>
    [Fact]
    public async Task StepThatFailsWhileTheHandlerWaits_IsNoSuspension()
    {
        var journal = WireHost.Invocation(async ctx =>
        {
            var step = ctx.RunAsync<string>("charge card", async () =>
            {
                await Task.Delay(100);
                throw new HttpRequestException("down");
            });
            return await ctx.Race(step, ctx.CallFuture<string>("Other", "Handle", (object?)1));
        });

        Assert.Equal("error 500", await _host.AttemptAsync(journal));

        Assert.Equal("down", Single(InvocationFailed).Error?.Message);
        Assert.DoesNotContain(_log.Entries, entry => entry.EventId == InvocationSuspending);
    }

    /// <summary>The abort timeout of Restate, a killed invocation and a restart all look like this.</summary>
    [Theory]
    [InlineData("step that stops", null)]
    [InlineData("step that goes on", null)]
    [InlineData("wait", null)]
    [InlineData("step that fails", "down")]
    [InlineData("handler that gives up", "sold out")]
    public async Task LostConnection_IsOneWarningThatNamesTheReasons(string work, string? error)
    {
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var journal = WireHost.Invocation(async ctx =>
        {
            ctx.Aborted.UnsafeRegister(_ => lost.TrySetResult(), null);
            if (work == "wait")
                await ctx.Sleep(TimeSpan.FromHours(1));
            try
            {
                await ctx.Run("long step", async () =>
                {
                    if (work == "step that stops")
                        await Task.Delay(Timeout.Infinite, ctx.Aborted);
                    await lost.Task;
                    if (work == "step that fails")
                        throw new HttpRequestException(error);
                });
            }
            catch (OperationCanceledException) when (work == "handler that gives up")
            {
                throw new TerminalException(error!);
            }

            return "";
        });
        using var attempt = await _host.OpenAsync(journal);
        await attempt.UntilAsync(work == "wait" ? MessageType.SleepCommand : MessageType.RunCommand);

        attempt.Abort();

        await UntilLoggedAsync(ReaderStopped, ReaderFailed);
        AssertLostConnection(error);
    }

    /// <summary>Restate first ends the request, for the inactivity timeout, and closes the connection later.</summary>
    [Fact]
    public async Task AbortTimeout_EndsTheStepWithAWarning()
    {
        var journal = WireHost.Invocation(async ctx =>
        {
            await ctx.Run("long step", () => Task.Delay(Timeout.Infinite, ctx.Aborted));
            return "";
        });
        using var attempt = await _host.OpenAsync(journal);
        await attempt.UntilAsync(MessageType.RunCommand);

        attempt.CloseRequest();
        await UntilLoggedAsync(RequestEnded);
        attempt.Abort();

        await UntilLoggedAsync(ConnectionLost);
        AssertLostConnection(null);
    }

    /// <summary>Here only the request fails, and the token of the attempt is not cancelled.</summary>
    [Fact]
    public async Task BrokenRequest_IsALostConnection()
    {
        using var factory = LoggerFactory.Create(logging => logging.AddProvider(_log).SetMinimumLevel(LogLevel.Trace));
        using var attempt = new PipeAttempt(async ctx =>
        {
            await ctx.Sleep(TimeSpan.FromHours(1));
            return "";
        }, factory);
        await attempt.UntilAsync(MessageType.SleepCommand);

        await attempt.LoseConnectionAsync();

        AssertLostConnection(null);
    }

    [Theory]
    [InlineData("the inactivity timeout")]
    [InlineData("a stop of the host")]
    [InlineData("the result")]
    public async Task NormalEndOfAnAttempt_IsNoLostConnection(string end)
    {
        var journal = WireHost.Invocation(async ctx =>
        {
            await ctx.Sleep(TimeSpan.FromHours(1));
            return "slept";
        });
        using var attempt = await _host.OpenAsync(journal);
        await attempt.UntilAsync(MessageType.SleepCommand);

        if (end == "the inactivity timeout")
            attempt.CloseRequest();
        else if (end == "a stop of the host")
            _host.BeginStop();
        else
            attempt.Send(journal.FinishSleep());
        Assert.Equal(end == "the result" ? "output \"slept\"" : "suspended", await attempt.FinishAsync());
        attempt.Abort();

        await Task.Delay(200);
        Assert.DoesNotContain(_log.Entries, entry => entry.Level > LogLevel.Information && entry.EventId != 15);
    }

    [Fact]
    public async Task LambdaFunctionThatRunsOutOfTime_IsAWarningOfItsOwn()
    {
        var journal = WireHost.Invocation(async ctx =>
        {
            await ctx.Run("long step", () => Task.Delay(Timeout.Infinite, ctx.Aborted));
            return "";
        });

        Assert.Equal("error 500", await _host.LambdaAttemptAsync(journal, TimeSpan.FromSeconds(1)));

        var entry = Assert.Single(LambdaLog.Entries, entry => entry.EventId == FunctionTimedOut);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains("timeout of the function", entry.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(LambdaLog.Entries, entry => entry.EventId == ConnectionLost);
    }

    private void AssertLostConnection(string? error)
    {
        var entry = Single(ConnectionLost);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains("connection to Restate was lost", entry.Message, StringComparison.Ordinal);
        Assert.Contains("abort timeout", entry.Message, StringComparison.Ordinal);
        Assert.Contains("restart", entry.Message, StringComparison.Ordinal);
        Assert.Contains("invocationId=wire-invocation", entry.Message, StringComparison.Ordinal);
        Assert.Equal(error, entry.Error?.Message);
        Assert.DoesNotContain(_log.Entries, entry =>
            entry.EventId is InvocationFailed or TerminalFailure or InvocationSuspending or ReaderFailed);
    }

    private async Task UntilLoggedAsync(params int[] eventIds)
    {
        using var timeout = new CancellationTokenSource(Patience);
        while (!_log.Entries.Any(entry => eventIds.Contains(entry.EventId)))
            await Task.Delay(20, timeout.Token);
    }

    private static RetryPolicy Tries(int number)
    {
        return new RetryPolicy { InitialDelay = TimeSpan.Zero, MaxAttempts = number };
    }

    private (int EventId, LogLevel Level, string Message, Exception? Error) Single(int eventId)
    {
        return Assert.Single(_log.Entries, entry => entry.EventId == eventId);
    }

    private async Task FailAsync(int eventId)
    {
        switch (eventId)
        {
            case InvocationFailed:
                await _host.AttemptAsync(WireHost.Invocation(_ => throw new HttpRequestException("down")));
                break;
            case TerminalFailure:
                await _host.AttemptAsync(WireHost.Invocation(_ => throw new TerminalException("sold out")));
                break;
            case ProtocolError:
                await _host.PostAsync(Frame.Of(MessageType.End, new Gen.EndMessage()).Encode());
                break;
            case JournalMismatch:
                var journal = WireHost.Invocation(async ctx => await ctx.Run("new", () => ""));
                journal.Add(MessageType.RunCommand, new Gen.RunCommandMessage { Name = "old", ResultCompletionId = 1 });
                await _host.AttemptAsync(journal);
                break;
            case InputUnreadable:
                await _host.PostAsync([
                    .. Frame.Of(MessageType.Start, new Gen.StartMessage { DebugId = "inv", KnownEntries = 1 }).Encode(),
                    .. Frame.Of(MessageType.InputCommand,
                        new Gen.InputCommandMessage { Value = ServerJournal.Json(17) }).Encode()
                ]);
                break;
            default:
                await _host.AttemptAsync(WireHost.Invocation(async ctx =>
                    await ctx.Run<string>("charge card", () => throw new HttpRequestException("down"), Tries(2))));
                break;
        }
    }

    private sealed class LoggedLambda : RestateLambdaHandler
    {
        public override void Register()
        {
            Bind<ScriptedService>();
            UseLoggerFactory(new LoggerFactory([LambdaLog]));
        }
    }

    private static WebApplication OwnApp(ILoggerProvider log)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders().AddProvider(log).AddFilter("Microsoft", LogLevel.None).SetMinimumLevel(LogLevel.Trace);
        builder.WebHost.ConfigureKestrel(kestrel =>
            kestrel.ListenAnyIP(0, listen => listen.Protocols = HttpProtocols.Http2));
        builder.Services.AddRestate(options => options.AddService<ScriptedService>());
        var app = builder.Build();
        app.MapRestate();
        return app;
    }
}
