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
}
