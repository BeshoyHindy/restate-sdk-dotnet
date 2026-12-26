using Restate.Sdk.Internal.Protocol;

namespace Restate.Sdk.Tests.Wire;

/// <summary>
///     Some commands are written without a flush. Restate has to get them before the handler waits, because
///     the result that the handler waits for may depend on them.
/// </summary>
public class LateCommandTests
{
    private static readonly StateKey<string> State = new("state");

    private static readonly Dictionary<MessageType, Action<WorkflowContext>> Commands = new()
    {
        [MessageType.SetStateCommand] = ctx => ctx.Set(State, "value"),
        [MessageType.ClearStateCommand] = ctx => ctx.Clear("state"),
        [MessageType.ClearAllStateCommand] = ctx => ctx.ClearAll(),
        [MessageType.GetEagerStateCommand] = ctx => Assert.True(ctx.Get(State).IsCompletedSuccessfully),
        [MessageType.GetEagerStateKeysCommand] = ctx => Assert.True(ctx.StateKeys().IsCompletedSuccessfully),
        [MessageType.CompleteAwakeableCommand] = ctx => ctx.ResolveAwakeable("sign_1other", "value"),
        [MessageType.CompletePromiseCommand] = ctx => ctx.ResolvePromise("promise", "value"),
        [MessageType.RunCommand] = ctx => ctx.RunAsync("step", () => Never<string>())
    };

    // Each starts something and returns the wait for it. The command is written in between.
    private static readonly Dictionary<string, Func<WorkflowContext, Func<Task>>> Waits = new()
    {
        ["awakeable"] = ctx => On(ctx.Awakeable<string>()),
        ["awakeable value"] = ctx =>
        {
            var awakeable = ctx.Awakeable<string>();
            return async () => await awakeable.Value;
        },
        ["signal"] = ctx => On(ctx.Signal<string>("signal")),
        ["signal by index"] = ctx => On(ctx.Signal<string>()),
        ["call future"] = ctx => On(ctx.CallFuture<string>("Other", "Echo")),
        ["timer"] = ctx => On(ctx.Timer(TimeSpan.FromHours(1))),
        ["step"] = ctx => On(ctx.RunAsync("step", () => Never<string>())),
        ["call"] = ctx =>
        {
            var call = ctx.Call<string>("Other", "Echo");
            return async () => await call;
        },
        ["sleep"] = ctx =>
        {
            var sleep = ctx.Sleep(TimeSpan.FromHours(1));
            return async () => await sleep;
        },
        ["promise"] = ctx =>
        {
            var promise = ctx.Promise<string>("other");
            return async () => await promise;
        },
        ["All"] = ctx => On(ctx, futures => ctx.All(futures).AsTask()),
        ["Race"] = ctx => On(ctx, futures => ctx.Race(futures).AsTask()),
        ["Any"] = ctx => On(ctx, futures => ctx.Any(futures).AsTask()),
        ["AllSettled"] = ctx => On(ctx, futures => ctx.AllSettled(futures).AsTask()),
        ["WaitAll"] = ctx => On(ctx, async futures =>
        {
            await foreach (var _ in ctx.WaitAll(futures))
            {
            }
        }),
        ["Task.WhenAll"] = ctx => On(ctx, futures => Task.WhenAll(futures.Select(f => f.GetResult().AsTask()))),
        ["task made before the command"] = ctx =>
        {
            var wait = ctx.Awakeable<string>().GetResult().AsTask();
            return () => Task.WhenAll(wait);
        },
        ["All started before the command"] = ctx =>
        {
            var wait = ctx.All(ctx.Awakeable<string>(), ctx.Awakeable<string>());
            return async () => await wait;
        }
    };

    public static TheoryData<string> CommandNames => [.. Commands.Keys.Select(type => type.ToString())];

    public static TheoryData<string> WaitNames => [.. Waits.Keys];

    [Theory]
    [MemberData(nameof(CommandNames))]
    public async Task CommandBeforeAWait_IsSent(string command)
    {
        var type = Enum.Parse<MessageType>(command);

        await AssertSentAsync(type, Commands[type], Waits["awakeable"]);
    }

    [Theory]
    [MemberData(nameof(WaitNames))]
    public async Task CommandBeforeAnyKindOfWait_IsSent(string wait)
    {
        await AssertSentAsync(MessageType.SetStateCommand, ctx => ctx.Set(State, "value"), Waits[wait]);
    }

    [Fact]
    public async Task RejectedAwakeableBeforeAWait_IsSent()
    {
        await AssertSentAsync(MessageType.CompleteAwakeableCommand,
            ctx => ctx.RejectAwakeable("sign_1other", "reason"), Waits["awakeable"]);
    }

    [Fact]
    public async Task RejectedPromiseBeforeAWait_IsSent()
    {
        await AssertSentAsync(MessageType.CompletePromiseCommand,
            ctx => ctx.RejectPromise("promise", "reason"), Waits["awakeable"]);
    }

    [Fact]
    public async Task ResultIsAlreadyThere_NothingIsSent()
    {
        var passed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var goOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var journal = new ServerJournal("");
        using var attempt = new PipeAttempt(async ctx =>
        {
            var awakeable = ctx.Awakeable<string>();
            await awakeable.GetResult();
            ctx.Set(State, "value");
            await awakeable.GetResult();
            await ctx.All(awakeable, awakeable);
            passed.SetResult();
            await goOn.Task;
            return "";
        });
        attempt.Send(journal.ResolveAwakeable(17, "answer").Encode());

        await passed.Task.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.False(attempt.HasUnread());
        goOn.SetResult();
        Assert.Equal([MessageType.SetStateCommand, MessageType.OutputCommand, MessageType.End],
            (await attempt.ReadToEndAsync()).Select(frame => frame.Type));
    }

    private static async Task AssertSentAsync(MessageType type, Action<WorkflowContext> command,
        Func<WorkflowContext, Func<Task>> start)
    {
        using var attempt = new PipeAttempt(async ctx =>
        {
            var wait = start(ctx);
            command(ctx);
            await wait();
            return "";
        });

        await attempt.UntilAsync(type);
    }

    private static Func<Task> On(IDurableFuture future)
    {
        return async () => await future.GetResult();
    }

    private static Func<Task> On(WorkflowContext ctx, Func<IDurableFuture<string>[], Task> wait)
    {
        var futures = new IDurableFuture<string>[] { ctx.Awakeable<string>(), ctx.Signal<string>("signal") };
        return () => wait(futures);
    }

    private static Task<T> Never<T>()
    {
        return new TaskCompletionSource<T>().Task;
    }
}
