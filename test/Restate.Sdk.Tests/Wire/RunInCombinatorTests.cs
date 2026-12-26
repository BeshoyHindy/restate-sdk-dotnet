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
