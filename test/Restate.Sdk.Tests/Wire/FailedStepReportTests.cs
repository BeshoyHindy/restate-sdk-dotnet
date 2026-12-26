using Gen = Restate.Sdk.Internal.Protocol.Generated;

namespace Restate.Sdk.Tests.Wire;

/// <summary>What Restate learns about a failed attempt: the step it comes from, and never the stack trace.</summary>
public class FailedStepReportTests(WireHost host) : IClassFixture<WireHost>
{
    [Theory]
    [InlineData("Run")]
    [InlineData("RunAsync")]
    [InlineData("wrapped")]
    [InlineData("beside a wait")]
    public async Task FailedStep_IsNamedWithItsPlaceInTheJournal(string how)
    {
        var journal = WireHost.Invocation(async ctx =>
        {
            await ctx.Run("reserve", () => 1);
            switch (how)
            {
                case "Run":
                    return await ctx.Run("charge card", FailAsync);
                case "RunAsync":
                    return (await ctx.All(ctx.RunAsync("charge card", FailAsync), ctx.RunAsync("mail", () => Task.FromResult(""))))[0];
                case "wrapped":
                    try
                    {
                        return await ctx.Run("charge card", FailAsync);
                    }
                    catch (HttpRequestException ex)
                    {
                        throw new InvalidOperationException("The order failed.", ex);
                    }
                default:
                    return await ctx.Race(ctx.RunAsync("charge card", FailAsync),
                        ctx.CallFuture<string>("Other", "Handle", (object?)1));
            }
        });

        AssertNames("charge card", 2, await ErrorAsync(journal));
        // The next attempt replays the first step and runs the second one again.
        AssertNames("charge card", 2, await ErrorAsync(journal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ErrorOfTheHandler_NamesNoStep(bool afterAFailedStep)
    {
        var journal = WireHost.Invocation(async ctx =>
        {
            try
            {
                await ctx.Run("charge card", () => afterAFailedStep ? FailAsync() : Task.FromResult(""));
            }
            catch (HttpRequestException)
            {
                // The handler goes on, and fails for another reason.
            }

            throw new InvalidOperationException("The order is empty.");
        });

        var error = await ErrorAsync(journal);

        Assert.Equal("The order is empty.", error.Message);
        Assert.False(error.HasRelatedCommandIndex);
        Assert.False(error.HasRelatedCommandName);
        Assert.False(error.HasRelatedCommandType);
    }

    /// <summary>The function has no time left, and the step is what took it.</summary>
    [Fact]
    public async Task StepThatIsCutOffOnLambda_IsNamed()
    {
        var journal = WireHost.Invocation(async ctx =>
        {
            await ctx.Run("long step", () => Task.Delay(Timeout.Infinite, ctx.Aborted));
            return "";
        });

        Assert.Equal("error 500", await host.LambdaAttemptAsync(journal, TimeSpan.FromSeconds(1)));

        AssertNames("long step", 1, journal.Error!);
    }

    private static async Task<string> FailAsync()
    {
        await Task.Delay(20);
        throw new HttpRequestException("The card service is down.");
    }

    private static void AssertNames(string step, uint index, Gen.ErrorMessage error)
    {
        Assert.Equal(step, error.RelatedCommandName);
        Assert.Equal(index, error.RelatedCommandIndex);
        Assert.Equal(0x0411u, error.RelatedCommandType);
        Assert.Equal("", error.Stacktrace);
    }

    private async Task<Gen.ErrorMessage> ErrorAsync(ServerJournal journal)
    {
        Assert.Equal("error 500", await host.AttemptAsync(journal));
        return journal.Error!;
    }
}
