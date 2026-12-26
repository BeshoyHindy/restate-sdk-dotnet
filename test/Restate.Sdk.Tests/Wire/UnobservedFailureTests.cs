using System.Collections.Concurrent;
using Restate.Sdk.Internal.Protocol;
using Restate.Sdk.Internal.StateMachine;
using Restate.Sdk.Testing;
using Gen = Restate.Sdk.Internal.Protocol.Generated;

namespace Restate.Sdk.Tests.Wire;

/// <summary>
///     A failure that the handler does not wait for is no error of the process, so it must not reach
///     <see cref="TaskScheduler.UnobservedTaskException" />, where error trackers listen. The tests run
///     alone, because the event reports the failures of the whole process.
/// </summary>
[Collection(nameof(UnobservedFailureTests))]
[CollectionDefinition(nameof(UnobservedFailureTests), DisableParallelization = true)]
public class UnobservedFailureTests(WireHost host) : IClassFixture<WireHost>
{
    private const string Cancelled = "The invocation was cancelled.";
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    /// <summary>What a handler can start and never await.</summary>
    public static TheoryData<string> Waits =>
    [
        "Future", "Awakeable", "Signal", "UntypedSignal", "NamedSignal", "Timer", "TimerResult", "FutureResult", "UntypedResult",
        "AwakeableResult", "Call", "Send", "Sleep", "Attach", "All", "Race", "Any", "AllSettled"
    ];

    [Theory]
    [MemberData(nameof(Waits))]
    public async Task CancelledWait_RaisesNothing(string wait)
    {
        await AssertNothingUnobserved(Cancelled, async () =>
        {
            var journal = WireHost.Invocation(ctx => StartAndSleep(ctx, wait));
            using (var attempt = await host.OpenAsync(journal))
            {
                await attempt.UntilAsync(MessageType.SleepCommand);
                if (wait == "Sleep")
                    await attempt.UntilAsync(MessageType.SleepCommand);
                attempt.Send(journal.Cancel());
                Assert.Equal("output \"done\"", await attempt.FinishAsync());
            }

            // Once more from the journal, where the cancel is there before the handler starts.
            await host.LambdaAttemptAsync(journal);
        });
    }

    [Theory]
    [MemberData(nameof(Waits))]
    public async Task WaitOfASuspendedInvocation_RaisesNothing(string wait)
    {
        await AssertNothingUnobserved(new SuspensionException().Message, async () =>
            Assert.Equal("suspended", await host.LambdaAttemptAsync(WireHost.Invocation(ctx => StartAndSleep(ctx, wait)))));
    }

    [Theory]
    [InlineData("Future")]
    [InlineData("FutureResult")]
    [InlineData("Call")]
    [InlineData("Awakeable")]
    [InlineData("AwakeableResult")]
    [InlineData("NamedSignal")]
    [InlineData("AllSettled")]
    [InlineData("Race")]
    public async Task FailedWait_RaisesNothing(string wait)
    {
        var reason = Guid.NewGuid().ToString();
        await AssertNothingUnobserved(reason, async () =>
        {
            var journal = WireHost.Invocation(ctx => StartAndSleep(ctx, wait));
            using (var attempt = await host.OpenAsync(journal))
            {
                await attempt.UntilAsync(MessageType.SleepCommand);
                attempt.Send(Fail(journal, wait, reason));
                attempt.Send(journal.FinishSleep());
                Assert.Equal("output \"done\"", await attempt.FinishAsync());
            }

            await host.LambdaAttemptAsync(journal);
        });
    }

    [Fact]
    public async Task FutureOfAnotherClass_ThatLosesARace_RaisesNothing()
    {
        var reason = Guid.NewGuid().ToString();
        await AssertNothingUnobserved(reason, async () =>
        {
            var journal = WireHost.Invocation(async ctx =>
                await ctx.Race(ctx.RunAsync("wins", () => Task.FromResult("done")), new SlowlyFailingFuture(reason)));
            Assert.Equal("output \"done\"", await host.AttemptAsync(journal));
        });
    }

    [Fact]
    public async Task MockContext_RunNobodyAwaits_RaisesNothing()
    {
        var reason = Guid.NewGuid().ToString();
        await AssertNothingUnobserved(reason, () =>
        {
            new MockContext().RunAsync<int>("fails", () => Task.FromException<int>(new TerminalException(reason)));
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task MockContext_UntypedResultNobodyAwaits_RaisesNothing()
    {
        var reason = Guid.NewGuid().ToString();
        await AssertNothingUnobserved(reason, () =>
        {
            IDurableFuture run = new MockContext().RunAsync<int>("fails",
                () => Task.FromException<int>(new TerminalException(reason)));
            _ = run.GetResult();
            return Task.CompletedTask;
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MockContext_RejectedPromiseNobodyAwaits_RaisesNothing(bool rejectedFirst)
    {
        var reason = Guid.NewGuid().ToString();
        await AssertNothingUnobserved(reason, () =>
        {
            var ctx = new MockWorkflowContext();
            if (rejectedFirst)
                ctx.RejectPromise("approval", reason);
            _ = ctx.Promise<string>("approval");
            if (!rejectedFirst)
                ctx.RejectPromise("approval", reason);
            return Task.CompletedTask;
        });
    }

    private static async Task AssertNothingUnobserved(string message, Func<Task> invoke)
    {
        var unobserved = new ConcurrentQueue<Exception>();

        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs args)
        {
            foreach (var exception in args.Exception.Flatten().InnerExceptions)
                unobserved.Enqueue(exception);
        }

        // What the tests before this one left behind does not count.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            await invoke();
            await Task.Delay(100);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            Assert.DoesNotContain(unobserved, exception => exception.Message == message);
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }
    }

    private static async Task<string> StartAndSleep(Context ctx, string wait)
    {
        Start(ctx, wait);
        try
        {
            await ctx.Sleep(Hour);
        }
        catch (TerminalException)
        {
        }

        return "done";
    }

    private static void Start(Context ctx, string wait)
    {
        switch (wait)
        {
            case "Awakeable":
                _ = ctx.Awakeable<string>();
                return;
            case "AwakeableResult":
                _ = ctx.Awakeable<string>().GetResult();
                return;
            case "Signal":
                _ = ctx.Signal<string>();
                return;
            case "UntypedSignal":
                _ = ((IDurableFuture)ctx.Signal<string>()).GetResult();
                return;
            case "NamedSignal":
                _ = ctx.Signal<string>("approved");
                return;
            case "Timer":
                _ = ctx.Timer(Hour);
                return;
            case "TimerResult":
                _ = ctx.Timer(Hour).GetResult();
                return;
            case "Call":
                _ = ctx.Call<string>("Other", "Handle", (object?)1);
                return;
            case "Send":
                _ = ctx.Send("Other", "Handle", 1);
                return;
            case "Sleep":
                _ = ctx.Sleep(Hour);
                return;
            case "Attach":
                _ = ctx.Attach<string>("inv_other");
                return;
        }

        var future = ctx.CallFuture<string>("Other", "Handle", (object?)1);
        switch (wait)
        {
            case "FutureResult":
                _ = future.GetResult();
                break;
            case "UntypedResult":
                _ = ((IDurableFuture)future).GetResult();
                break;
            case "All":
                _ = ctx.All(future);
                break;
            case "Race":
                _ = ctx.Race(future);
                break;
            case "Any":
                _ = ctx.Any(future);
                break;
            case "AllSettled":
                _ = ctx.AllSettled(future);
                break;
        }
    }

    private static Frame Fail(ServerJournal journal, string wait, string reason)
    {
        return wait switch
        {
            "Awakeable" or "AwakeableResult" => journal.RejectAwakeable(17, reason),
            "NamedSignal" => journal.Add(MessageType.SignalNotification,
                new Gen.SignalNotificationMessage { Name = "approved", Failure = new Gen.Failure { Code = 500, Message = reason } }),
            _ => journal.FailCall(reason)
        };
    }

    private sealed class SlowlyFailingFuture(string reason) : IDurableFuture<string>
    {
        public string? InvocationId => null;

        public async ValueTask<string> GetResult()
        {
            await Task.Delay(20);
            throw new TerminalException(reason);
        }

        async ValueTask<object?> IDurableFuture.GetResult()
        {
            return await GetResult();
        }
    }
}
