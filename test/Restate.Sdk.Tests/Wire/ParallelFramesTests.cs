using Restate.Sdk.Internal.Protocol;
using Gen = Restate.Sdk.Internal.Protocol.Generated;

namespace Restate.Sdk.Tests.Wire;

/// <summary>Calls and steps that start together write frames while the frames before them are still sent.</summary>
public class ParallelFramesTests(WireHost host) : IClassFixture<WireHost>
{
    private const int Count = 8;

    [Fact]
    public async Task CallsStartedTogether_ArriveWholeAndInOrder_BeforeTheSuspension()
    {
        var created = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var attempt = new PipeAttempt(async ctx =>
        {
            var calls = StartCalls(ctx, Count, 2_000);
            created.SetResult();
            return string.Concat(await ctx.All(calls));
        });
        await created.Task;
        attempt.CloseRequest();

        var frames = await attempt.ReadToEndAsync();

        AssertCalls(frames[..^1], Count, 2_000);
        Assert.Equal(MessageType.Suspension, frames[^1].Type);
    }

    [Fact]
    public async Task StepsThatEndTogether_ArriveWhole_BeforeTheOutput()
    {
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var attempt = new PipeAttempt(async ctx =>
        {
            // Its flush is pending when the results of the steps are written.
            ctx.Awakeable<string>();
            var steps = StartSteps(ctx, Count, 2_000, () => go.Task);
            go.SetResult();
            return string.Concat(await ctx.All(steps));
        });
        await go.Task;

        var frames = await attempt.ReadToEndAsync();

        AssertSteps(frames[..^2], Count, 2_000);
        Assert.Equal([MessageType.OutputCommand, MessageType.End], frames[^2..].Select(frame => frame.Type));
    }

    [Fact]
    public async Task FlushIsCancelled_TheErrorFollowsTheFramesBeforeIt()
    {
        var created = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var attempt = new PipeAttempt(async ctx =>
        {
            var calls = StartCalls(ctx, Count, 100);
            created.SetResult();
            return string.Concat(await ctx.All(calls));
        });
        await created.Task;
        attempt.Abort();

        var frames = await attempt.ReadToEndAsync();

        AssertCalls(frames[..^2], Count, 100);
        Assert.Equal([MessageType.Error, MessageType.End], frames[^2..].Select(frame => frame.Type));
    }

    [Fact]
    public async Task ConnectionIsLostDuringAFlush_TheAttemptEnds()
    {
        var created = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var attempt = new PipeAttempt(async ctx =>
        {
            var calls = StartCalls(ctx, Count, 2_000);
            created.SetResult();
            return string.Concat(await ctx.All(calls));
        });
        await created.Task;

        await attempt.LoseConnectionAsync();
    }

    // Kestrel accepts a write during a flush, but then it can repeat bytes or stop sending. That depends on
    // the moment, so one attempt shows nothing.
    [Theory]
    [InlineData(40, 5_000)]
    [InlineData(40, 1_000)]
    public async Task OverHttp2_CallsStartedTogether_AllArriveWholeAndInOrder(int count, int size)
    {
        for (var i = 0; i < 25; i++)
        {
            var journal = WireHost.Invocation(async ctx => string.Concat(await ctx.All(StartCalls(ctx, count, size))));
            using var attempt = await host.OpenAsync(journal);

            for (var call = 0; call < count; call++)
                await attempt.UntilAsync(MessageType.CallCommand);

            AssertCalls(attempt.Received, count, size);
        }
    }

    [Fact]
    public async Task OverHttp2_StepsThatEndTogether_AllArriveWhole()
    {
        for (var i = 0; i < 100; i++)
        {
            var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var journal = WireHost.Invocation(async ctx =>
            {
                var steps = StartSteps(ctx, Count, 2_000, () => go.Task);
                go.SetResult();
                return string.Concat(await ctx.All(steps));
            });
            using var attempt = await host.OpenAsync(journal);

            await attempt.FinishAsync();

            AssertSteps(attempt.Received[..^2], Count, 2_000);
        }
    }

    private static IDurableFuture<string>[] StartCalls(Context ctx, int count, int size)
    {
        var calls = new IDurableFuture<string>[count];
        for (var i = 0; i < count; i++)
            calls[i] = ctx.CallFuture<string>("Other", "Echo", (object)Payload(i, size));
        return calls;
    }

    private static IDurableFuture<string>[] StartSteps(Context ctx, int count, int size, Func<Task> until)
    {
        return [.. Enumerable.Range(0, count).Select(i => ctx.RunAsync($"step {i}", async () =>
        {
            await until();
            return Payload(i, size);
        }))];
    }

    private static string Payload(int index, int size)
    {
        return new string((char)('a' + index % 26), size);
    }

    private static void AssertCalls(List<Frame> frames, int count, int size)
    {
        Assert.Equal(
            Enumerable.Range(0, count).Select(i => $"\"{Payload(i, size)}\""),
            frames.Select(frame =>
            {
                Assert.Equal(MessageType.CallCommand, frame.Type);
                return Gen.CallCommandMessage.Parser.ParseFrom(frame.Payload).Parameter.ToStringUtf8();
            }));
    }

    /// <summary>The commands of the steps are in order. Each result comes later and once, in any order.</summary>
    private static void AssertSteps(List<Frame> frames, int count, int size)
    {
        var steps = frames.Where(frame => frame.Type == MessageType.RunCommand)
            .Select(frame => Gen.RunCommandMessage.Parser.ParseFrom(frame.Payload)).ToList();
        var results = frames.Where(frame => frame.Type == MessageType.ProposeRunCompletion)
            .Select(frame => Gen.ProposeRunCompletionMessage.Parser.ParseFrom(frame.Payload))
            .ToDictionary(result => result.ResultCompletionId, result => result.Value.ToStringUtf8());

        Assert.Equal(2 * count, frames.Count);
        Assert.Equal(Enumerable.Range(0, count).Select(i => $"step {i}"), steps.Select(step => step.Name));
        Assert.Equal(
            Enumerable.Range(0, count).Select(i => $"\"{Payload(i, size)}\""),
            steps.Select(step => results[step.ResultCompletionId]));
    }
}
