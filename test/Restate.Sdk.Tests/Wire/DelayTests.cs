using Restate.Sdk.Internal.Protocol;
using Gen = Restate.Sdk.Internal.Protocol.Generated;

namespace Restate.Sdk.Tests.Wire;

/// <summary>Delays and sleeps in a handler that end after the year 9999, or before now.</summary>
public class DelayTests(WireHost host) : IClassFixture<WireHost>
{
    public static TheoryData<string, Func<Context, ValueTask>> TooLong => new()
    {
        { "Sleep", ctx => ctx.Sleep(TimeSpan.MaxValue) },
        { "Send", async ctx => await ctx.Send("S", "H", delay: TimeSpan.MaxValue) },
        { "typed Send", async ctx => await ctx.Send<string>("S", "H", "request", options: SendOptions.AfterDelay(TimeSpan.MaxValue)) },
        // The handler never awaits this one, so the error must come from the call itself.
        { "Timer", ctx => { _ = ctx.Timer(TimeSpan.MaxValue); return ValueTask.CompletedTask; } }
    };

    [Theory]
    [MemberData(nameof(TooLong))]
    public async Task EndAfterTheYear9999_ThrowsBeforeAnythingIsRecorded(string operation, Func<Context, ValueTask> tooLong)
    {
        ArgumentOutOfRangeException? error = null;
        var journal = WireHost.Invocation(async ctx =>
        {
            error = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await tooLong(ctx));
            // The next attempt replays this sleep, and the error must not take its place.
            await ctx.Sleep(TimeSpan.FromHours(1));
            return operation;
        });

        Assert.Equal("suspended", await host.AttemptAsync(journal));
        journal.FinishSleep();

        Assert.Equal($"output \"{operation}\"", await host.AttemptAsync(journal));
        Assert.Contains("9999", error!.Message, StringComparison.Ordinal);
        Assert.Equal("Sleep Output", journal.Commands);
    }

    /// <summary><c>ctx.Sleep(deadline - now)</c> is negative once the deadline has passed.</summary>
    [Theory]
    [InlineData(-1)]
    [InlineData(-100 * 365)]
    [InlineData(int.MinValue)]
    public async Task NegativeDuration_EndsNow(int days)
    {
        var duration = days == int.MinValue ? TimeSpan.MinValue : TimeSpan.FromDays(days);
        var journal = WireHost.Invocation(async ctx =>
        {
            _ = ctx.Timer(duration);
            await ctx.Sleep(duration);
            return "";
        });
        var sending = WireHost.Invocation(async ctx => (await ctx.Send("S", "H", delay: duration)).InvocationId);

        var sleeps = (await host.SendAsync(journal)).Where(frame => frame.Type == MessageType.SleepCommand)
            .Select(frame => Gen.SleepCommandMessage.Parser.ParseFrom(frame.Payload)).ToList();
        var send = Gen.OneWayCallCommandMessage.Parser.ParseFrom(
            Assert.Single(await host.SendAsync(sending), frame => frame.Type == MessageType.OneWayCallCommand).Payload);

        Assert.Equal(2, sleeps.Count);
        Assert.All(sleeps, sleep => Assert.InRange(sleep.WakeUpTime, 0UL, (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        Assert.Equal(0UL, send.InvokeTime);
    }

    /// <summary>The longest time until the year 10000 depends on the clock, so it must not decide what throws.</summary>
    [Fact]
    public async Task DurationUntilTheLastMomentOfTheYear9999_IsTheLatestEnd()
    {
        var journal = WireHost.Invocation(async ctx =>
        {
            await ctx.Sleep(DateTimeOffset.MaxValue - DateTimeOffset.UtcNow.AddSeconds(-5));
            return "";
        });

        var sleep = Gen.SleepCommandMessage.Parser.ParseFrom(
            Assert.Single(await host.SendAsync(journal), frame => frame.Type == MessageType.SleepCommand).Payload);

        Assert.Equal((ulong)DateTimeOffset.MaxValue.ToUnixTimeMilliseconds(), sleep.WakeUpTime);
    }
}
