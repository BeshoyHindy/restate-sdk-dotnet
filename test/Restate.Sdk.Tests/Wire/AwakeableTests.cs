using Restate.Sdk.Internal.Protocol;

namespace Restate.Sdk.Tests.Wire;

/// <summary>The server records every delivery to an awakeable, so one invocation can hold several.</summary>
public class AwakeableTests(WireHost host) : IClassFixture<WireHost>
{
    private const uint Awakeable = 17;

    [Theory]
    [InlineData("resolve first", "resolve second", "output \"first\"")]
    [InlineData("resolve approved", "reject timeout", "output \"approved\"")]
    [InlineData("reject timeout", "resolve approved", "output \"rejected: timeout\"")]
    public async Task SecondDelivery_DoesNotChangeTheReplay(string first, string second, string expected)
    {
        var journal = AwaitThenSleep();
        using (var attempt = await host.OpenAsync(journal))
        {
            attempt.Send(Deliver(journal, first));
            await attempt.UntilAsync(MessageType.SleepCommand);
            attempt.Send(Deliver(journal, second));
            attempt.CloseRequest();
            Assert.Equal("suspended", await attempt.FinishAsync());
        }

        journal.FinishSleep();

        Assert.Equal(expected, await host.AttemptAsync(journal));
    }

    [Fact]
    public async Task TwoDeliveriesBeforeTheWait_FirstWins()
    {
        var journal = AwaitThenSleep();
        Deliver(journal, "resolve first");
        Deliver(journal, "resolve second");

        Assert.Equal("suspended", await host.LambdaAttemptAsync(journal));
        journal.FinishSleep();

        Assert.Equal("output \"first\"", await host.LambdaAttemptAsync(journal));
    }

    [Fact]
    public async Task SecondDelivery_DoesNotChangeTheWinnerOfARace()
    {
        var journal = WireHost.Invocation(async ctx =>
        {
            var approval = ctx.Awakeable<string>();
            return await ctx.Race(ctx.Awakeable<string>(), approval);
        });
        Deliver(journal, "resolve approval");
        journal.ResolveAwakeable(Awakeable + 1, "other");
        Deliver(journal, "resolve again");

        Assert.Equal("output \"approval\"", await host.LambdaAttemptAsync(journal));
    }

    private static ServerJournal AwaitThenSleep()
    {
        return WireHost.Invocation(async ctx =>
        {
            string answer;
            try
            {
                answer = await ctx.Awakeable<string>().Value;
            }
            catch (TerminalException ex)
            {
                answer = $"rejected: {ex.Message}";
            }

            await ctx.Sleep(TimeSpan.FromHours(1));
            return answer;
        });
    }

    private static Frame Deliver(ServerJournal journal, string delivery)
    {
        var (verb, value) = (delivery.Split(' ')[0], delivery.Split(' ')[1]);
        return verb == "resolve"
            ? journal.ResolveAwakeable(Awakeable, value)
            : journal.RejectAwakeable(Awakeable, value);
    }
}
