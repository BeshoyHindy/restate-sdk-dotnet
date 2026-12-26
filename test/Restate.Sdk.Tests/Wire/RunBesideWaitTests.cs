using Restate.Sdk.Internal.Protocol;

namespace Restate.Sdk.Tests.Wire;

/// <summary>
///     A <c>RunAsync</c> that executes while the handler waits for something else. The attempt suspends
///     once the run has ended, because the next attempt would execute it again.
/// </summary>
public class RunBesideWaitTests(WireHost host) : IClassFixture<WireHost>
{
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    public static TheoryData<string> Waits =>
        ["Sleep", "Call", "Awakeable", "Race", "AllSettled", "WaitAll"];

    [Theory]
    [MemberData(nameof(Waits))]
    public async Task Lambda_RunExecutesOnce(string wait)
    {
        var executions = 0;
        var journal = WireHost.Invocation(async ctx =>
        {
            var run = ctx.RunAsync("work", () => WorkAsync(() => executions++));
            await WaitAsync(ctx, wait);
            return await run.GetResult();
        });

        Assert.Equal("suspended", await host.LambdaAttemptAsync(journal));
        Assert.True(journal.HasRunResult);
        // The handler does not need the run yet, so its result starts no attempt.
        Assert.DoesNotContain("Run", journal.WaitsFor, StringComparison.Ordinal);

        Finish(journal, wait);
        Assert.Equal("output \"done\"", await host.LambdaAttemptAsync(journal));
        Assert.Equal(1, executions);
    }

    /// <summary>The call wins while the request is open, and the run still executes when it ends.</summary>
    [Fact]
    public async Task Kestrel_RunThatLosesARace_ExecutesOnce()
    {
        var executions = 0;
        var mayEnd = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var journal = WireHost.Invocation(async ctx =>
        {
            var first = await ctx.Race(ctx.RunAsync("work", async () =>
                {
                    executions++;
                    await mayEnd.Task;
                    return "run";
                }), ctx.CallFuture<string>("Other", "Handle", (object?)1));
            await ctx.Sleep(Hour);
            return first;
        });

        using (var attempt = await host.OpenAsync(journal))
        {
            await attempt.UntilAsync(MessageType.CallCommand);
            attempt.Send(journal.FinishCall("call"));
            await attempt.UntilAsync(MessageType.SleepCommand);
            attempt.CloseRequest();
            await Task.Delay(100); // Time for a wrong suspension.
            mayEnd.SetResult();
            Assert.Equal("suspended", await attempt.FinishAsync());
        }

        Assert.True(journal.HasRunResult);
        Assert.Equal("Sleep", journal.WaitsFor);
        journal.FinishSleep();
        Assert.Equal("output \"call\"", await host.AttemptAsync(journal));
        Assert.Equal(1, executions);
    }

    /// <summary>The handler unwinds only after the run, so the run can go on with what the handler disposes.</summary>
    [Theory]
    [InlineData("Sleep")]
    [InlineData("Race")]
    public async Task Lambda_RunCanUseWhatTheHandlerDisposes(string wait)
    {
        var journal = WireHost.Invocation(async ctx =>
        {
            using var gate = new SemaphoreSlim(1);
            var run = ctx.RunAsync("work", async () =>
            {
                await Task.Delay(100);
                await gate.WaitAsync();
                return "done";
            });
            if (wait == "Race")
                return await ctx.Race(run, ctx.CallFuture<string>("Other", "Handle", (object?)1));
            await ctx.Sleep(Hour);
            return await run.GetResult();
        });

        Assert.Equal("suspended", await host.LambdaAttemptAsync(journal));
        Assert.True(journal.HasRunResult);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Lambda_FunctionEndsDuringTheRun_Suspends(bool runSeesTheAbort)
    {
        var journal = WireHost.Invocation(async ctx =>
        {
            _ = ctx.RunAsync("work", async () =>
            {
                await Task.Delay(
                    Timeout.Infinite,
                    runSeesTheAbort ? ctx.Aborted : CancellationToken.None
                );
                return "done";
            });
            await ctx.Sleep(Hour);
            return "slept";
        });

        Assert.Equal(
            "suspended",
            await host.LambdaAttemptAsync(journal, TimeSpan.FromSeconds(1)).WaitAsync(Patience)
        );
        Assert.Equal("Sleep", journal.WaitsFor);
        journal.FinishSleep();
        Assert.Equal(
            "output \"slept\"",
            await host.LambdaAttemptAsync(journal).WaitAsync(Patience)
        );
    }

    /// <summary>Nothing asks for the run, so its failure must not end the attempt.</summary>
    [Fact]
    public async Task Lambda_RunThatNobodyAwaitsFails_Suspends()
    {
        var journal = WireHost.Invocation(async ctx =>
        {
            _ = ctx.RunAsync<string>("work", async () =>
            {
                await Task.Delay(100);
                throw new HttpRequestException("Connection refused.");
            });
            await ctx.Sleep(Hour);
            return "slept";
        });

        Assert.Equal("suspended", await host.LambdaAttemptAsync(journal));
        journal.FinishSleep();
        Assert.Equal("output \"slept\"", await host.LambdaAttemptAsync(journal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Lambda_WaitInsideTheRun_Suspends(bool raced)
    {
        var journal = WireHost.Invocation(async ctx =>
        {
            var run = ctx.RunAsync("work", async () =>
                "done " + await ctx.CallFuture<string>("Other", "Handle", (object?)1).GetResult()
            );
            return raced ? await ctx.Race(run, ctx.Awakeable<string>()) : await run.GetResult();
        });

        Assert.Equal("suspended", await host.LambdaAttemptAsync(journal).WaitAsync(Patience));
        journal.FinishCall("call");
        if (await host.LambdaAttemptAsync(journal).WaitAsync(Patience) == "suspended")
            await host.LambdaAttemptAsync(journal).WaitAsync(Patience);
        Assert.Equal("output \"done call\"", journal.Outcome);
    }

    /// <summary>One branch of the handler sleeps and the other goes on from the run, before the sleep ends.</summary>
    [Fact]
    public async Task Lambda_BranchThatAwaitsTheRun_GoesOnAtOnce()
    {
        var journal = WireHost.Invocation(async ctx =>
        {
            var run = ctx.RunAsync("work", () => WorkAsync(() => { }));
            var timer = ctx.Timer(Hour);
            var branch = BranchAsync();
            await timer.GetResult();
            await branch;
            return "both";

            async Task BranchAsync()
            {
                var work = await run.GetResult();
                await ctx.Run($"use-{work}", () => 0);
            }
        });

        for (
            var attempt = 0;
            attempt < 3 && !journal.Commands.Contains("use-done", StringComparison.Ordinal);
            attempt++
        )
        {
            Assert.Equal("suspended", await host.LambdaAttemptAsync(journal));
            if (!journal.Commands.Contains("use-done", StringComparison.Ordinal))
                Assert.Contains("Run(work)", journal.WaitsFor, StringComparison.Ordinal);
        }

        Assert.Equal("Run(work) Sleep Run(use-done)", journal.Commands);
    }

    private static async Task<string> WorkAsync(Action started)
    {
        started();
        await Task.Delay(100);
        return "done";
    }

    private static async Task WaitAsync(Context ctx, string wait)
    {
        switch (wait)
        {
            case "Sleep":
                await ctx.Sleep(Hour);
                break;
            case "Call":
                await ctx.CallFuture<string>("Other", "Handle", (object?)1).GetResult();
                break;
            case "Awakeable":
                await ctx.Awakeable<string>().Value;
                break;
            default:
                await RunInCombinatorTests.Combine(
                    ctx,
                    wait,
                    ctx.CallFuture<string>("Other", "Handle", (object?)1)
                );
                break;
        }
    }

    private static void Finish(ServerJournal journal, string wait)
    {
        if (wait == "Sleep")
            journal.FinishSleep();
        else if (wait == "Awakeable")
            journal.ResolveAwakeable(17, "a");
        else
            journal.FinishCall("call");
    }
}
