using Restate.Sdk.Internal.Protocol;

namespace Restate.Sdk.Tests.Wire;

/// <summary>What the combinators make of a run that executes in the attempt.</summary>
public class RunInCombinatorTests(WireHost host) : IClassFixture<WireHost>
{
    public static TheoryData<string> Combinators => ["All", "Race", "Any", "AllSettled", "WaitAll"];

    [Theory]
    [MemberData(nameof(Combinators))]
    public async Task RunThatFailsWithAnOrdinaryException_IsRetried(string combinator)
    {
        await FailThenRecover(combinator, new HttpRequestException("Connection refused."));
    }

    [Theory]
    [MemberData(nameof(Combinators))]
    public async Task RunWhoseOwnTimeoutPasses_IsRetried(string combinator)
    {
        await FailThenRecover(combinator, new TaskCanceledException("The request timed out."));
    }

    [Theory]
    [InlineData("Any", "output \"ok\"")]
    [InlineData("AllSettled", "output \"!TerminalException ok\"")]
    [InlineData("WaitAll", "output \"!TerminalException ok\"")]
    public async Task RunThatFailsForGood_IsAFailedBranch(string combinator, string outcome)
    {
        var journal = WireHost.Invocation(ctx =>
        {
            var refused = ctx.RunAsync<string>("refused", () => throw new TerminalException("No.", 400));
            return Combine(ctx, combinator, refused, ctx.RunAsync("ok", () => SlowlyAsync("ok")));
        });

        Assert.Equal(outcome, await host.LambdaAttemptAsync(journal));
    }

    [Theory]
    [InlineData("Any")]
    [InlineData("AllSettled")]
    [InlineData("WaitAll")]
    public async Task RunThatStopsBecauseTheAttemptIsAborted_IsAFailedBranch(string combinator)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var journal = WireHost.Invocation(async ctx =>
        {
            var run = ctx.RunAsync("work", async () =>
            {
                started.SetResult();
                await Task.Delay(Timeout.Infinite, ctx.Aborted);
                return "done";
            });
            // Creating it sends the command of the run, so that the response starts.
            ctx.Awakeable<string>();
            try
            {
                seen.SetResult(await Combine(ctx, combinator, run));
            }
            catch (Exception ex)
            {
                seen.SetResult(ex is AggregateException all ? "!" + all.InnerExceptions[0].GetType().Name : ex.ToString());
            }

            return "";
        });

        using (await host.OpenAsync(journal))
            await started.Task;

        Assert.Equal("!TaskCanceledException", await seen.Task.WaitAsync(TimeSpan.FromSeconds(20)));
    }

    [Theory]
    [InlineData("All", "Call", "output \"run call\"")]
    [InlineData("AllSettled", "Call", "output \"run call\"")]
    [InlineData("WaitAll", "Run(work) Call", "output \"run call\"")]
    [InlineData("Race", "Run(work) Call", "output \"run\"")]
    [InlineData("Any", "Run(work) Call", "output \"run\"")]
    public async Task Lambda_RunBesideAnOpenCall_ExecutesOnce(string combinator, string waitsFor, string outcome)
    {
        var executions = 0;
        var journal = WireHost.Invocation(ctx => Combine(ctx, combinator,
            ctx.RunAsync("work", () =>
            {
                executions++;
                return SlowlyAsync("run");
            }),
            ctx.CallFuture<string>("Other", "Handle", (object?)1)));

        Assert.Equal("suspended", await host.LambdaAttemptAsync(journal));
        Assert.True(journal.HasRunResult);
        Assert.Equal(waitsFor, journal.WaitsFor);
        journal.FinishCall("call");

        Assert.Equal(outcome, await host.LambdaAttemptAsync(journal));
        Assert.Equal(1, executions);
    }

    [Theory]
    [MemberData(nameof(Combinators))]
    public async Task Kestrel_RequestEndsDuringTheRun_RunExecutesOnce(string combinator)
    {
        var executions = 0;
        var requestEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var journal = WireHost.Invocation(ctx => Combine(ctx, combinator,
            ctx.RunAsync("work", async () =>
            {
                executions++;
                await requestEnded.Task;
                return await SlowlyAsync("run");
            }),
            ctx.CallFuture<string>("Other", "Handle", (object?)1)));

        using (var attempt = await host.OpenAsync(journal))
        {
            await attempt.UntilAsync(MessageType.CallCommand);
            attempt.CloseRequest();
            requestEnded.SetResult();
            await attempt.FinishAsync();
        }

        Assert.True(journal.HasRunResult);
        if (journal.Outcome == "suspended")
        {
            journal.FinishCall("call");
            await host.AttemptAsync(journal);
        }

        Assert.Equal(combinator is "Race" or "Any" ? "output \"run\"" : "output \"run call\"", journal.Outcome);
        Assert.Equal(1, executions);
    }

    [Theory]
    [InlineData("Race", true)]
    [InlineData("Race", false)]
    [InlineData("Any", true)]
    [InlineData("Any", false)]
    [InlineData("WaitAll", true)]
    [InlineData("WaitAll", false)]
    public async Task Lambda_CallThatEndsBeforeTheRun_IsFirstOnEveryAttempt(string combinator, bool runHasEnded)
    {
        var journal = WireHost.Invocation(async ctx =>
        {
            var run = ctx.RunAsync("work", () => SlowlyAsync("run"));
            var call = ctx.CallFuture<string>("Other", "Handle", (object?)1);
            if (runHasEnded)
                await run.GetResult();
            var first = await First(ctx, combinator, run, call);
            await ctx.Run($"use-{first}", () => 0);
            await ctx.Sleep(TimeSpan.FromHours(1));
            return first;
        });

        // The server records the result of the call before that of the run. It cannot tell the
        // attempt, whose input is closed.
        foreach (var frame in await host.SendAsync(journal))
        {
            journal.Record(frame);
            if (frame.Type == MessageType.CallCommand)
                journal.FinishCall("call");
        }

        for (var attempt = 0; attempt < 5 && !journal.Commands.Contains("Sleep"); attempt++)
            Assert.Equal("suspended", await host.LambdaAttemptAsync(journal));
        journal.FinishSleep();

        Assert.Equal("output \"call\"", await host.LambdaAttemptAsync(journal));
        Assert.Equal("Run(work) Call Run(use-call) Sleep Output", journal.Commands);
    }

    [Fact]
    public async Task Lambda_CallThatFailsBeforeTheRun_IsWhatAllThrowsOnEveryAttempt()
    {
        var journal = WireHost.Invocation(async ctx =>
        {
            var run = ctx.RunAsync<string>("work", async () =>
            {
                await Task.Delay(50);
                throw new TerminalException("run", 400);
            });
            try
            {
                await ctx.All(run, ctx.CallFuture<string>("Other", "Handle", (object?)1));
            }
            catch (TerminalException failure)
            {
                await ctx.Run($"undo-{failure.Message}", () => 0);
                await ctx.Sleep(TimeSpan.FromHours(1));
            }

            return "done";
        });

        foreach (var frame in await host.SendAsync(journal))
        {
            journal.Record(frame);
            if (frame.Type == MessageType.CallCommand)
                journal.FailCall("call");
        }

        Assert.Equal("suspended", await host.LambdaAttemptAsync(journal));
        journal.FinishSleep();

        Assert.Equal("output \"done\"", await host.LambdaAttemptAsync(journal));
        Assert.Equal("Run(work) Call Run(undo-call) Sleep Output", journal.Commands);
    }

    [Fact]
    public async Task Lambda_WaitAllOfTwoRunsAndAnOpenCall_KeepsBothResults()
    {
        var executions = 0;
        var journal = WireHost.Invocation(ctx => First(ctx, "WaitAll",
            ctx.CallFuture<string>("Other", "Handle", (object?)1), Work(ctx, "slow", 200), Work(ctx, "fast", 50)));

        Assert.Equal("suspended", await host.LambdaAttemptAsync(journal));
        Assert.Equal("output \"fast\"", await host.LambdaAttemptAsync(journal));
        Assert.Equal(2, executions);

        IDurableFuture<string> Work(Context ctx, string name, int milliseconds)
        {
            return ctx.RunAsync(name, async () =>
            {
                Interlocked.Increment(ref executions);
                await Task.Delay(milliseconds);
                return name;
            });
        }
    }

    /// <summary>The other run ends too, because the next attempt would execute it again.</summary>
    [Theory]
    [InlineData("Race", "output \"fast\"")]
    [InlineData("Any", "output \"fast\"")]
    [InlineData("All", "failed 400")]
    public async Task Lambda_RunThatDecides_LetsTheOtherRunEnd(string combinator, string outcome)
    {
        var executions = 0;
        var journal = DecidedByTheFastRun(combinator, async () =>
        {
            Interlocked.Increment(ref executions);
            return await SlowlyAsync(await SlowlyAsync("slow"));
        });

        Assert.Equal("suspended", await host.LambdaAttemptAsync(journal));
        Assert.Equal(outcome, await host.LambdaAttemptAsync(journal));
        Assert.Equal(1, executions);
    }

    [Theory]
    [InlineData("Race", "output \"fast\"")]
    [InlineData("Any", "output \"fast\"")]
    [InlineData("All", "failed 400")]
    public async Task Lambda_RunThatDecidesBesideOneThatNeverEnds_WakesTheInvocation(string combinator, string outcome)
    {
        var journal = DecidedByTheFastRun(combinator, () => new TaskCompletionSource<string>().Task);

        Assert.Equal("suspended",
            await host.LambdaAttemptAsync(journal, TimeSpan.FromSeconds(3)).WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Equal("Run(fast) Call", journal.WaitsFor);
        Assert.Equal(outcome, await host.LambdaAttemptAsync(journal).WaitAsync(TimeSpan.FromSeconds(20)));
    }

    /// <summary>
    ///     A run can take longer than the function may. The attempt then suspends before the function is
    ///     stopped, which is no failure, and the call can still go on.
    /// </summary>
    [Theory]
    [InlineData("All", false)]
    [InlineData("All", true)]
    [InlineData("Race", false)]
    [InlineData("Race", true)]
    [InlineData("Any", false)]
    [InlineData("Any", true)]
    [InlineData("AllSettled", false)]
    [InlineData("AllSettled", true)]
    [InlineData("WaitAll", false)]
    [InlineData("WaitAll", true)]
    public async Task Lambda_FunctionEndsDuringTheRun_Suspends(string combinator, bool runSeesTheAbort)
    {
        var journal = WireHost.Invocation(ctx => Combine(ctx, combinator,
            ctx.RunAsync("work", async () =>
            {
                await Task.Delay(Timeout.Infinite, runSeesTheAbort ? ctx.Aborted : CancellationToken.None);
                return "run";
            }),
            ctx.CallFuture<string>("Other", "Handle", (object?)1)));

        var attempt = host.LambdaAttemptAsync(journal, TimeSpan.FromSeconds(1));

        Assert.Equal("suspended", await attempt.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Equal("Call", journal.WaitsFor);
        Assert.False(journal.HasRunResult);
    }

    [Theory]
    [InlineData("Race")]
    [InlineData("Any")]
    public async Task Lambda_CallEndsWhileARunNeverDoes_DecidesTheNextAttempt(string combinator)
    {
        var journal = WireHost.Invocation(ctx => Combine(ctx, combinator,
            ctx.RunAsync("work", () => new TaskCompletionSource<string>().Task),
            ctx.CallFuture<string>("Other", "Handle", (object?)1)));

        await host.LambdaAttemptAsync(journal, TimeSpan.FromSeconds(1)).WaitAsync(TimeSpan.FromSeconds(20));
        journal.FinishCall("call");

        Assert.Equal("output \"call\"", await host.LambdaAttemptAsync(journal).WaitAsync(TimeSpan.FromSeconds(20)));
    }

    /// <summary>A cancel arrives before the input closes, or with the journal; it ends the wait, not the run.</summary>
    [Theory]
    [InlineData("All")]
    [InlineData("Race")]
    public async Task Lambda_CancelledInvocation_DoesNotWaitForTheRun(string combinator)
    {
        var journal = WireHost.Invocation(ctx => Combine(ctx, combinator,
            ctx.RunAsync("work", () => new TaskCompletionSource<string>().Task),
            ctx.CallFuture<string>("Other", "Handle", (object?)1)));
        await host.LambdaAttemptAsync(journal, TimeSpan.FromSeconds(1)).WaitAsync(TimeSpan.FromSeconds(20));
        journal.Cancel();

        Assert.Equal("failed 409", await host.LambdaAttemptAsync(journal).WaitAsync(TimeSpan.FromSeconds(20)));
    }

    [Theory]
    [MemberData(nameof(Combinators))]
    public async Task Lambda_RunFailsBesideAnOpenCall_IsRetried(string combinator)
    {
        var journal = WireHost.Invocation(ctx => Combine(ctx, combinator,
            ctx.RunAsync<string>("work", async () =>
            {
                await Task.Delay(50);
                throw new HttpRequestException("Connection refused.");
            }),
            ctx.CallFuture<string>("Other", "Handle", (object?)1)));

        Assert.Equal("error 500", await host.LambdaAttemptAsync(journal));
    }

    [Fact]
    public async Task Lambda_RaceWonByARunThatFailsForGood_FailsTheInvocation()
    {
        var journal = WireHost.Invocation(ctx => Combine(ctx, "Race",
            ctx.RunAsync<string>("work", async () =>
            {
                await Task.Delay(50);
                throw new TerminalException("No.", 418);
            }),
            ctx.CallFuture<string>("Other", "Handle", (object?)1)));

        Assert.Equal("suspended", await host.LambdaAttemptAsync(journal));
        Assert.Equal("failed 418", await host.LambdaAttemptAsync(journal));
    }

    private static ServerJournal DecidedByTheFastRun(string combinator, Func<Task<string>> slow)
    {
        return WireHost.Invocation(ctx => Combine(ctx, combinator,
            ctx.RunAsync("slow", slow),
            ctx.RunAsync("fast", () => combinator == "All" ? throw new TerminalException("No.", 400) : SlowlyAsync("fast")),
            ctx.CallFuture<string>("Other", "Handle", (object?)1)));
    }

    private async Task FailThenRecover(string combinator, Exception failure)
    {
        var attempts = 0;
        var attemptEnded = new TaskCompletionSource<string>();
        var journal = WireHost.Invocation(ctx =>
        {
            var first = ++attempts == 1;
            var flaky = ctx.RunAsync("flaky", () => first ? Task.FromException<string>(failure) : Task.FromResult("ok"));
            return Combine(ctx, combinator, flaky, ctx.RunAsync("slow", () => attemptEnded.Task));
        });

        var frames = await host.SendAsync(journal);
        attemptEnded.SetResult("ok");
        frames.ForEach(frame => journal.Record(frame));

        // The slow run still executes when the attempt ends, and the attempt does not wait for it.
        Assert.Equal("error 500", journal.Outcome);
        Assert.Equal([MessageType.RunCommand, MessageType.RunCommand, MessageType.Error, MessageType.End],
            frames.Select(frame => frame.Type));

        Assert.Equal(combinator is "Race" or "Any" ? "output \"ok\"" : "output \"ok ok\"",
            await host.LambdaAttemptAsync(journal));
    }

    private static async Task<string> SlowlyAsync(string result)
    {
        await Task.Delay(100);
        return result;
    }

    private static async Task<string> First(Context ctx, string combinator, params IDurableFuture<string>[] futures)
    {
        if (combinator is "Race" or "Any")
            return await Combine(ctx, combinator, futures);
        await foreach (var (future, _) in ctx.WaitAll(futures))
            return await ((IDurableFuture<string>)future).GetResult();
        return "";
    }

    /// <summary>Waits for the futures and returns their results, a failed one as <c>!</c> and its type.</summary>
    internal static async Task<string> Combine(Context ctx, string combinator, params IDurableFuture<string>[] futures)
    {
        switch (combinator)
        {
            case "All":
                return string.Join(" ", await ctx.All(futures));
            case "Race":
                return await ctx.Race(futures);
            case "Any":
                return await ctx.Any(futures);
            case "AllSettled":
                return string.Join(" ", (await ctx.AllSettled(futures)).Select(result =>
                    result.IsSuccess ? result.Value : "!" + result.Error.GetType().Name));
            default:
                var ended = new List<string>();
                await foreach (var (future, error) in ctx.WaitAll(futures))
                    ended.Add(error is null
                        ? await ((IDurableFuture<string>)future).GetResult()
                        : "!" + error.GetType().Name);
                return string.Join(" ", ended);
        }
    }
}
