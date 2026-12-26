using Google.Protobuf;
using Restate.Sdk.Internal.Protocol;
using Gen = Restate.Sdk.Internal.Protocol.Generated;

namespace Restate.Sdk.Tests.Wire;

/// <summary>
///     A request can have any type, so C# accepts options or a token in its place. The called handler
///     would get them as its input, and the options would have no effect.
/// </summary>
public class MisplacedOptionsTests(WireHost host) : IClassFixture<WireHost>
{
    private static readonly CallOptions Call = CallOptions.WithIdempotencyKey("order-1");
    private static readonly SendOptions Send = SendOptions.AfterDelay(TimeSpan.FromHours(1));

    public static TheoryData<string, Func<Context, ValueTask>> Mistakes => new()
    {
        { "Call<T>(service, handler, request: null, callOptions)", async ctx => await ctx.Call<string>("S", "H", Call) },
        { "Call<T>(service, key, handler, request: null, callOptions)", async ctx => await ctx.Call<string>("S", "k", "H", Send) },
        { "Call<T>(service, handler, request: null, callOptions)", async ctx => await ctx.Call<string>("S", "H", Send) },
        { "Call<T>(service, handler)", async ctx => await ctx.Call<string>("S", "H", ctx.Aborted) },
        { "CallFuture<T>(service, handler, request: null, callOptions)", async ctx => await ctx.CallFuture<string>("S", "H", Call).GetResult() },
        { "CallFuture<T>(service, key, handler, request: null, callOptions)", async ctx => await ctx.CallFuture<string>("S", "k", "H", Send).GetResult() },
        { "CallFuture<T>(service, handler)", async ctx => await ctx.CallFuture<string>("S", "H", ctx.Aborted).GetResult() },
        { "Send(service, handler, request: null, sendOptions)", async ctx => await ctx.Send("S", "H", Send) },
        { "Send(service, key, handler, request: null, sendOptions)", async ctx => await ctx.Send("S", "k", "H", Call) },
        { "Send(service, handler, request: null, sendOptions)", async ctx => await ctx.Send("S", "H", Call) },
        { "Send(service, handler)", async ctx => await ctx.Send("S", "H", ctx.Aborted) },
        { "Send(service, key, handler)", async ctx => await ctx.Send("S", "k", "H", ctx.Aborted) }
    };

    [Theory]
    [MemberData(nameof(Mistakes))]
    public async Task OptionsOrTokenInPlaceOfTheRequest_ThrowBeforeAnythingIsRecorded(string form,
        Func<Context, ValueTask> mistake)
    {
        ArgumentException? error = null;
        var journal = WireHost.Invocation(async ctx =>
        {
            error = await Assert.ThrowsAsync<ArgumentException>(async () => await mistake(ctx));
            return await ctx.Run("next", () => "went on");
        });

        Assert.Equal("output \"went on\"", await host.AttemptAsync(journal));

        Assert.Contains(form, error!.Message, StringComparison.Ordinal);
        Assert.Equal("Run(next) Output", journal.Commands);
    }

    /// <summary>The forms that the errors above tell the caller to write.</summary>
    [Fact]
    public async Task OptionsWithoutARequest_ArriveAsOptions()
    {
        var journal = WireHost.Invocation(async ctx =>
        {
            _ = ctx.CallFuture<string>("S", "H", request: null, Call);
            _ = ctx.CallFuture<string>("S", "k", "H", request: null, Call);
            return await ctx.Call<string>("S", "H", request: null, Call);
        });
        var keyed = WireHost.Invocation(async ctx => await ctx.Call<string>("S", "k", "H", request: null, Call));
        var send = WireHost.Invocation(async ctx =>
            (await ctx.Send("S", "H", request: null, SendOptions.WithIdempotencyKey("order-1"))).InvocationId);
        var keyedSend = WireHost.Invocation(async ctx =>
            (await ctx.Send("S", "k", "H", request: null, SendOptions.WithIdempotencyKey("order-1"))).InvocationId);

        List<Frame> frames = [.. await host.SendAsync(journal), .. await host.SendAsync(keyed)];
        var calls = frames.Where(frame => frame.Type == MessageType.CallCommand)
            .Select(frame => Gen.CallCommandMessage.Parser.ParseFrom(frame.Payload)).ToList();
        Assert.Equal(["", "k", "", "k"], calls.Select(call => call.Key));
        Assert.All(calls, call =>
        {
            Assert.Equal("order-1", call.IdempotencyKey);
            Assert.Equal(ByteString.Empty, call.Parameter);
        });

        frames = [.. await host.SendAsync(send), .. await host.SendAsync(keyedSend)];
        var sends = frames.Where(frame => frame.Type == MessageType.OneWayCallCommand)
            .Select(frame => Gen.OneWayCallCommandMessage.Parser.ParseFrom(frame.Payload)).ToList();
        Assert.Equal(["", "k"], sends.Select(command => command.Key));
        Assert.All(sends, command =>
        {
            Assert.Equal("order-1", command.IdempotencyKey);
            Assert.Equal(ByteString.Empty, command.Parameter);
        });
    }

    /// <summary>A handler that catches the error must also catch it while the journal replays.</summary>
    [Fact]
    public async Task CaughtError_IsThrownAgainOnTheNextAttempt()
    {
        var caught = 0;
        var journal = WireHost.Invocation(async ctx =>
        {
            try
            {
                await ctx.Send("Audit", "Log", Send);
            }
            catch (ArgumentException)
            {
                caught++;
            }

            await ctx.Sleep(TimeSpan.FromHours(1));
            return "done";
        });
        Assert.Equal("suspended", await host.AttemptAsync(journal));
        journal.FinishSleep();

        Assert.Equal("output \"done\"", await host.AttemptAsync(journal));
        Assert.Equal(2, caught);
    }

    /// <summary>An older version of the SDK recorded the call. The invocation goes on once the code is right.</summary>
    [Fact]
    public async Task RecordedCall_ReplaysWithTheRightForm()
    {
        var fixedCode = false;
        var journal = WireHost.Invocation(async ctx => fixedCode
            ? await ctx.Call<string>("S", "H", request: null, Call)
            : await ctx.Call<string>("S", "H", (object?)new { idempotencyKey = "order-1" }));
        Assert.Equal("suspended", await host.AttemptAsync(journal));
        journal.FinishCall("done");
        fixedCode = true;

        Assert.Equal("output \"done\"", await host.AttemptAsync(journal));
    }
}
