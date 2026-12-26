using Restate.Sdk.Internal.Protocol;
using Gen = Restate.Sdk.Internal.Protocol.Generated;

namespace Restate.Sdk.Tests.Wire;

/// <summary>
///     A cancel has a place among the results the journal holds. An attempt that replays the journal
///     reads all of it before the handler starts, and must still take every branch the way it was
///     taken when the cancel arrived.
/// </summary>
public class CancelTests(WireHost host) : IClassFixture<WireHost>
{
    [Fact]
    public async Task RaceWonBeforeTheCancel_KeepsItsWinner()
    {
        var winners = new List<string>();
        var journal = WireHost.Invocation(async ctx =>
        {
            try
            {
                winners.Add(await ctx.Race(
                    ctx.CallFuture<string>("Other", "Slow", (object?)1),
                    ctx.CallFuture<string>("Other", "Fast", (object?)1)));
                await ctx.Sleep(TimeSpan.FromHours(1));
                return "slept";
            }
            catch (TerminalException)
            {
                await ctx.Run("undo", () => 1);
                throw;
            }
        });

        Assert.Equal("suspended", await host.AttemptAsync(journal));
        journal.FinishCall("fast");
        Assert.Equal("suspended", await host.AttemptAsync(journal));
        journal.Cancel();

        Assert.Equal("failed 409", await host.AttemptAsync(journal));
        Assert.Equal(["fast", "fast"], winners);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ResultAfterTheCancel_DoesNotUndoTheCancel(int cancels)
    {
        var failOnce = true;
        var journal = WireHost.Invocation(async ctx =>
        {
            try
            {
                var placed = await ctx.Call<string>("Orders", "Place", (object?)1);
                await ctx.Run("confirm", () => 1);
                return placed;
            }
            catch (TerminalException)
            {
                await ctx.Run("undo-order", () => 1);
                await ctx.Run("undo-payment", () => failOnce ? throw new InvalidOperationException("Try again.") : 1);
                return "undone";
            }
        });

        using (var attempt = await host.OpenAsync(journal))
        {
            await attempt.UntilAsync(MessageType.CallCommand);
            attempt.Send(journal.Cancel());
            Assert.Equal("error 500", await attempt.FinishAsync());
        }

        // The callee was not cancelled and still finishes, here also before a second cancel.
        failOnce = false;
        journal.FinishCall("placed");
        if (cancels == 2)
            journal.Cancel();

        Assert.Equal("output \"undone\"", await host.AttemptAsync(journal));
        Assert.Equal("Call Run(undo-order) Run(undo-payment) Output", journal.Commands);
    }

    [Fact]
    public async Task UndoStepWithoutARecordedResult_RunsAgain()
    {
        var undone = 0;
        var journal = WireHost.Invocation(async ctx =>
        {
            try
            {
                return await ctx.Call<string>("Orders", "Place", (object?)1);
            }
            catch (TerminalException)
            {
                await ctx.Run("undo", () => ++undone);
                return "undone";
            }
        });
        Assert.Equal("suspended", await host.AttemptAsync(journal));
        journal.Cancel();
        // The attempt crashed while the undo step ran: its command is recorded, its result is not.
        journal.Add(MessageType.RunCommand, new Gen.RunCommandMessage { Name = "undo", ResultCompletionId = 3 });

        Assert.Equal("output \"undone\"", await host.AttemptAsync(journal));
        Assert.Equal(1, undone);
    }

    [Fact]
    public async Task UndoSteps_AllRunAfterTheCancel()
    {
        var undone = new List<string>();
        var journal = WireHost.Invocation(async ctx =>
        {
            try
            {
                return await ctx.Call<string>("Orders", "Place", (object?)1);
            }
            catch (TerminalException)
            {
                await ctx.Run("undo-order", () => Undo("order"));
                await ctx.Run("undo-payment", () => Undo("payment"));
                return "undone";
            }
        });

        using var attempt = await host.OpenAsync(journal);
        await attempt.UntilAsync(MessageType.CallCommand);
        attempt.Send(journal.Cancel());

        Assert.Equal("output \"undone\"", await attempt.FinishAsync());
        Assert.Equal(["order", "payment"], undone);

        int Undo(string step)
        {
            undone.Add(step);
            return undone.Count;
        }
    }

    [Fact]
    public async Task HandlerThatCancelledItsOwnChild_ReplaysAfterACancel()
    {
        var journal = WireHost.Invocation(async ctx =>
        {
            var child = ctx.CallFuture<string>("Other", "Slow", (object?)1);
            await ctx.Sleep(TimeSpan.FromMinutes(1));
            await ctx.CancelInvocation(child.InvocationId!);
            return await ctx.Call<string>("Other", "Fast", (object?)1);
        });

        using (var attempt = await host.OpenAsync(journal))
        {
            await attempt.UntilAsync(MessageType.SleepCommand);
            attempt.Send(journal.FinishSleep());
            await attempt.UntilAsync(MessageType.SendSignalCommand);
            await attempt.UntilAsync(MessageType.CallCommand);
            attempt.CloseRequest();
            Assert.Equal("suspended", await attempt.FinishAsync());
        }

        journal.Cancel();

        Assert.Equal("failed 409", await host.AttemptAsync(journal));
    }

    [Theory]
    [InlineData("All")]
    [InlineData("Race")]
    [InlineData("Any")]
    [InlineData("AllSettled")]
    [InlineData("WaitAll")]
    public async Task CancelDuringACombinator_CancelsTheInvocation(string combinator)
    {
        var journal = WireHost.Invocation(ctx => RunInCombinatorTests.Combine(ctx, combinator,
            ctx.CallFuture<string>("Other", "Handle", (object?)1), ctx.Awakeable<string>()));

        using (var attempt = await host.OpenAsync(journal))
        {
            await attempt.UntilAsync(MessageType.CallCommand);
            attempt.Send(journal.Cancel());
            Assert.Equal("failed 409 The invocation was cancelled.", $"{await attempt.FinishAsync()} {journal.FailureMessage}");
        }
    }

    [Theory]
    [InlineData("All")]
    [InlineData("Race")]
    [InlineData("Any")]
    [InlineData("AllSettled")]
    [InlineData("WaitAll")]
    public async Task CancelBeforeTheReplayOfACombinator_CancelsTheInvocation(string combinator)
    {
        var journal = WireHost.Invocation(async ctx =>
        {
            try
            {
                return await RunInCombinatorTests.Combine(ctx, combinator,
                    ctx.CallFuture<string>("Other", "Handle", (object?)1), ctx.Awakeable<string>());
            }
            catch (TerminalException)
            {
                await ctx.Run("undo", () => 1);
                throw;
            }
        });
        Assert.Equal("suspended", await host.LambdaAttemptAsync(journal));
        journal.Cancel();
        journal.FinishCall("late");

        Assert.Equal("failed 409 The invocation was cancelled.",
            $"{await host.LambdaAttemptAsync(journal)} {journal.FailureMessage}");
        Assert.Equal("Call Run(undo) Output", journal.Commands);
    }

    [Fact]
    public async Task AnyWonBeforeTheCancel_KeepsItsWinner()
    {
        var journal = WireHost.Invocation(ctx =>
            RunInCombinatorTests.Combine(ctx, "Any", ctx.Awakeable<string>(),
                ctx.CallFuture<string>("Other", "Handle", (object?)1)));
        Assert.Equal("suspended", await host.LambdaAttemptAsync(journal));
        journal.FinishCall("call");
        journal.Cancel();

        Assert.Equal("output \"call\"", await host.LambdaAttemptAsync(journal));
    }

    /// <summary>
    ///     The server can record a cancel before the result of a run that this attempt already used. Every
    ///     attempt must then do the same with both.
    /// </summary>
    [Theory]
    [InlineData("Any", true, "output \"run\"", "Run(work) Call Run(picked run) Output")]
    [InlineData("Any", false, "output \"run\"", "Run(work) Call Run(picked run) Output")]
    [InlineData("AllSettled", true, "failed 409", "Run(work) Call Run(undo) Output")]
    [InlineData("AllSettled", false, "failed 409", "Run(work) Call Run(undo) Output")]
    [InlineData("WaitAll", true, "output \"run\"", "Run(work) Call Run(picked run) Output")]
    [InlineData("WaitAll", false, "output \"run\"", "Run(work) Call Run(picked run) Output")]
    public async Task CancelBesideARunThatSucceeds_IsTheSameInEitherOrder(string combinator, bool cancelFirst, string outcome,
        string commands)
    {
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var journal = WireHost.Invocation(async ctx =>
        {
            var run = ctx.RunAsync("work", () => release.Task);
            var call = ctx.CallFuture<string>("Other", "Handle", (object?)1);
            try
            {
                var picked = await PickAsync(ctx, combinator, run, call);
                await ctx.Run("picked " + picked, () => 1);
                return picked;
            }
            catch (TerminalException)
            {
                await ctx.Run("undo", () => 1);
                throw;
            }
        });

        using (var attempt = await host.OpenAsync(journal))
        {
            await attempt.UntilAsync(MessageType.CallCommand);
            if (cancelFirst)
            {
                attempt.Send(journal.Cancel());
                await Task.Delay(100); // The attempt has it before the run ends.
            }

            release.SetResult("run");
            if (!cancelFirst)
            {
                await attempt.UntilAsync(MessageType.ProposeRunCompletion);
                attempt.Send(journal.Cancel());
            }

            Assert.Equal(outcome, await attempt.FinishAsync());
        }

        Assert.Equal(commands, journal.Commands);
        journal.RemoveOutput();
        Assert.Equal(outcome, await host.LambdaAttemptAsync(journal));
        Assert.Equal(commands, journal.Commands);
    }

    /// <summary>The first result of WaitAll, or what the other combinators make of the futures.</summary>
    private static async Task<string> PickAsync(Context ctx, string combinator, params IDurableFuture<string>[] futures)
    {
        if (combinator != "WaitAll")
            return await RunInCombinatorTests.Combine(ctx, combinator, futures);

        await foreach (var (future, error) in ctx.WaitAll(futures))
            if (error is null)
                return await ((IDurableFuture<string>)future).GetResult();

        return "nothing";
    }

    [Fact]
    public async Task CancelBesideARunThatFails_CancelsAny()
    {
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var journal = WireHost.Invocation(ctx => RunInCombinatorTests.Combine(ctx, "Any",
            ctx.RunAsync("work", () => release.Task), ctx.CallFuture<string>("Other", "Handle", (object?)1)));

        using (var attempt = await host.OpenAsync(journal))
        {
            await attempt.UntilAsync(MessageType.CallCommand);
            attempt.Send(journal.Cancel());
            release.SetException(new TerminalException("No.", 400));
            Assert.Equal("failed 409", await attempt.FinishAsync());
        }
    }
}
