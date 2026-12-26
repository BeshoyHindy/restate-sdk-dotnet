using System.Collections.Concurrent;
using Restate.Sdk.Internal.Protocol;
using Gen = Restate.Sdk.Internal.Protocol.Generated;

namespace Restate.Sdk.Tests.Wire;

/// <summary>What a run leaves in the journal, and what a later attempt makes of it.</summary>
public class RunTests(WireHost host) : IClassFixture<WireHost>
{
    [Fact]
    public async Task RunExecutedAgain_DoesNotWakeTheSuspendedInvocation()
    {
        var journal = WireHost.Invocation(async ctx =>
        {
            await ctx.Run("charge", () => 1);
            await ctx.Sleep(TimeSpan.FromHours(1));
            return "done";
        });
        // The attempt crashed while the run executed: its command is recorded, its result is not.
        journal.Add(MessageType.RunCommand, new Gen.RunCommandMessage { Name = "charge", ResultCompletionId = 1 });

        Assert.Equal("suspended", await host.LambdaAttemptAsync(journal));

        // The result is recorded by now, so waiting for it would start the next attempt at once.
        Assert.Equal("Sleep", journal.WaitsFor);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(8)]
    [InlineData(50)]
    public async Task ConcurrentRuns_KeepEveryResult(int runs)
    {
        await RepeatAsync(200, async () =>
        {
            var journal = WireHost.Invocation(async ctx =>
            {
                var futures = Enumerable.Range(0, runs)
                    .Select(i => ctx.RunAsync($"run-{i}", async () =>
                    {
                        await Task.Delay(Random.Shared.Next(1, 20));
                        return i;
                    }))
                    .ToArray();
                return string.Join(" ", await ctx.All<int>(futures));
            });

            Assert.Equal($"output \"{string.Join(" ", Enumerable.Range(0, runs))}\"", await host.AttemptAsync(journal));
            Assert.Equal(string.Join(" ", Enumerable.Range(0, runs).Select(i => $"Run(run-{i})")) + " Output",
                journal.Commands);
        });
    }

    [Theory]
    [InlineData("first", "second")]
    [InlineData("same", "same")]
    public async Task RunsThatEndInReverseOrder_ReplayWithTheirOwnResults(string first, string second)
    {
        var journal = WireHost.Invocation(ctx => RunInReverseOrder(ctx, first, second, () => "slow"));

        Assert.Equal("suspended", await host.LambdaAttemptAsync(journal));
        journal.FinishSleep();

        Assert.Equal("output \"slow fast\"", await host.LambdaAttemptAsync(journal));
    }

    [Theory]
    [InlineData("first", "second")]
    [InlineData("same", "same")]
    public async Task RunThatFailsAfterALaterOneEnded_IsRetried(string first, string second)
    {
        var attempts = 0;
        var journal = WireHost.Invocation(ctx => RunInReverseOrder(ctx, first, second,
            () => ++attempts > 1 ? "slow" : throw new HttpRequestException("Not now.")));

        Assert.Equal("error 500", await host.LambdaAttemptAsync(journal));
        Assert.Equal("suspended", await host.LambdaAttemptAsync(journal));
        journal.FinishSleep();

        Assert.Equal("output \"slow fast\"", await host.LambdaAttemptAsync(journal));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task RaceOfARunAndACall_ReplaysToTheSameWinner(bool runEndsFirst, bool runIsTheFirstArgument)
    {
        await RepeatAsync(50, async () =>
        {
            var callWon = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var journal = WireHost.Invocation(async ctx =>
            {
                var run = ctx.RunAsync("work", async () =>
                {
                    if (!runEndsFirst)
                        await callWon.Task;
                    return "run";
                });
                var call = ctx.CallFuture<string>("Other", "Handle", (object?)1);
                var winner = runIsTheFirstArgument ? await ctx.Race(run, call) : await ctx.Race(call, run);
                callWon.TrySetResult();
                await ctx.All(run, call);
                await ctx.Sleep(TimeSpan.FromHours(1));
                return winner;
            });

            using (var attempt = await host.OpenAsync(journal))
            {
                await attempt.UntilAsync(MessageType.CallCommand);
                if (runEndsFirst && !journal.HasRunResult)
                    await attempt.UntilAsync(MessageType.ProposeRunCompletion);
                attempt.Send(journal.FinishCall("call"));
                await attempt.UntilAsync(MessageType.SleepCommand);
                attempt.CloseRequest();
                Assert.Equal("suspended", await attempt.FinishAsync());
            }

            journal.FinishSleep();

            Assert.Equal(runEndsFirst ? "output \"run\"" : "output \"call\"", await host.AttemptAsync(journal));
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RaceOfARunAndAnAwakeableResolvedEarlier_IsWonByTheAwakeable(bool runIsTheFirstArgument)
    {
        var raced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var journal = WireHost.Invocation(async ctx =>
        {
            // Nobody reads the response yet, so this result is still being flushed when the awakeable
            // is created, and the flush of the awakeable has to wait for it.
            var run = ctx.RunAsync("large", () => Task.FromResult(new string('x', 1_000_000)));
            var approval = ctx.Awakeable<string>();
            var race = runIsTheFirstArgument ? ctx.Race(run, approval) : ctx.Race(approval, run);
            raced.SetResult();
            var winner = await race;
            return winner.Length > 100 ? "run" : winner;
        });
        // Resolved while the invocation was suspended, so every replay has this result before the run's.
        journal.ResolveAwakeable(17, "approved");

        using var attempt = await host.OpenAsync(journal);
        await raced.Task;

        Assert.Equal("output \"approved\"", await attempt.FinishAsync());
    }

    [Fact]
    public async Task RaceOfRuns_ReplaysToTheSameWinner()
    {
        await RepeatAsync(200, async () =>
        {
            var winners = new List<int>();
            var journal = WireHost.Invocation(async ctx =>
            {
                var futures = Enumerable.Range(0, 3)
                    .Select(i => ctx.RunAsync($"run-{i}", async () =>
                    {
                        await Task.Delay(Random.Shared.Next(1, 4));
                        return i;
                    }))
                    .ToArray();
                winners.Add(await ctx.Race<int>(futures));
                await ctx.All<int>(futures);
                await ctx.Sleep(TimeSpan.FromHours(1));
                return "done";
            });

            Assert.Equal("suspended", await host.LambdaAttemptAsync(journal));
            journal.FinishSleep();
            Assert.Equal("output \"done\"", await host.LambdaAttemptAsync(journal));

            Assert.Equal(winners[0], winners[1]);
        });
    }

    [Theory]
    [InlineData("Suspend")]
    [InlineData("SuspendAfterACall")]
    [InlineData("FailTheRunAfterACall")]
    [InlineData("Return")]
    [InlineData("ReturnNothing")]
    [InlineData("Throw")]
    [InlineData("FailAnotherRun")]
    public async Task RunThatOutlivesItsAttempt_WritesNothingIntoAnotherResponse(string end)
    {
        await RepeatAsync(20, async () =>
        {
            // On one connection, because that is where the host uses a response writer again.
            using var connection = WireHost.CreateClient();
            var late = WireHost.Invocation(ctx => EndBeforeTheRun(ctx, end));
            using (var attempt = await host.OpenAsync(late, connection))
            {
                attempt.CloseRequest();
                await attempt.FinishAsync();
            }

            var other = WireHost.Invocation(async ctx =>
            {
                for (var i = 0; i < 4; i++)
                {
                    await Task.Delay(100);
                    await ctx.Run($"own-{i}", () => i);
                }

                return "done";
            });
            using (var attempt = await host.OpenAsync(other, connection))
                Assert.Equal("output \"done\"", await attempt.FinishAsync());

            Assert.Equal("Run(own-0) Run(own-1) Run(own-2) Run(own-3) Output", other.Commands);
        });
    }

    [Theory]
    [InlineData("AllSettled")]
    [InlineData("Return")]
    [InlineData("Suspend")]
    [InlineData("Replay")]
    public async Task RunWhoseFailureNobodyAwaits_LeavesNoUnobservedException(string end)
    {
        var marker = Guid.NewGuid().ToString();
        var unobserved = new ConcurrentQueue<Exception>();

        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs args)
        {
            foreach (var exception in args.Exception.InnerExceptions)
                unobserved.Enqueue(exception);
        }

        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            var journal = WireHost.Invocation(async ctx =>
            {
                var run = ctx.RunAsync<string>("fails", async () =>
                {
                    if (end == "Replay")
                        throw new TerminalException(marker, 400);
                    await Task.Delay(50);
                    throw new HttpRequestException(marker);
                });
                if (end == "AllSettled")
                    await ctx.AllSettled(run);
                if (end is "Suspend" or "Replay")
                    await ctx.Sleep(TimeSpan.FromHours(1));
                return "done";
            });
            await host.LambdaAttemptAsync(journal);
            // The failure is recorded by now, so the second attempt takes it from the journal.
            if (end == "Replay")
                await host.LambdaAttemptAsync(journal);

            // The run may end after its attempt. Collecting its task is what reports the exception.
            await Task.Delay(300);
            GC.Collect();
            GC.WaitForPendingFinalizers();

            Assert.DoesNotContain(unobserved, exception => exception.Message == marker);
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }
    }

    private static async Task<string> EndBeforeTheRun(Context ctx, string end)
    {
        var run = ctx.RunAsync("late", async () =>
        {
            await Task.Delay(200);
            return end == "FailTheRunAfterACall" ? throw new TerminalException("late", 400) : "late";
        });
        switch (end)
        {
            case "Suspend":
                await ctx.Sleep(TimeSpan.FromHours(1));
                return await run.GetResult();
            case "Return":
                return "done";
            case "ReturnNothing":
                return null!;
            case "Throw":
                throw new TerminalException("no", 400);
            case "FailAnotherRun":
                var fails = ctx.RunAsync<string>("fails", () => throw new HttpRequestException("Not now."));
                return (await ctx.AllSettled(run, fails))[0].Value!;
            default:
                await ctx.Call<string>("Other", "Handle", (object?)1);
                return await run.GetResult();
        }
    }

    private static async Task<string> RunInReverseOrder(Context ctx, string first, string second, Func<string> slow)
    {
        var fastEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowRun = ctx.RunAsync(first, async () =>
        {
            await fastEnded.Task;
            return slow();
        });
        var fastRun = ctx.RunAsync(second, () => Task.FromResult("fast"));
        await fastRun.GetResult();
        fastEnded.SetResult();
        var results = await ctx.All(slowRun, fastRun);
        await ctx.Sleep(TimeSpan.FromHours(1));
        return string.Join(" ", results);
    }

    /// <summary>Repeats a test that depends on timing, several at once so that the thread pool is busy.</summary>
    private static async Task RepeatAsync(int times, Func<Task> test)
    {
        await Parallel.ForAsync(0, times, new ParallelOptions { MaxDegreeOfParallelism = 20 },
            async (_, _) => await test());
    }
}
